using System.Drawing;
using System.IO.Compression;
using System.Text.Json;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.BedrockGeometry.Conversion;

namespace NEXUS3D.Conversion.Engine.Services;

internal sealed class VersionPalette
{
    private readonly List<(string Name, Vector3D Color, double Noise, double Opacity)> entries = [];
    private readonly Dictionary<int, BlockState> matches = [];
    public int DataVersion { get; private set; }
    public int Count => entries.Count;

    public BlockState Match(int r, int g, int b, int alpha)
    {
        int key = (alpha << 24) | (r << 16) | (g << 8) | b;
        if (matches.TryGetValue(key, out var found)) return found;
        var target = MinecraftBlockColors.ToOklab(r, g, b);
        double best = double.PositiveInfinity;
        string name = "";
        foreach (var entry in entries)
        {
            double opacityError = alpha / 255d - entry.Opacity;
            double error = .12 * opacityError * opacityError + (target - entry.Color).LengthSquared() + .08 * entry.Noise;
            if (error >= best) continue;
            best = error;
            name = entry.Name;
        }
        var state = new BlockState("minecraft", name);
        if (matches.Count < 65536) matches[key] = state;
        return state;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows6.1")]
    public static VersionPalette Load(string path, CancellationToken token)
    {
        using var jar = ZipFile.OpenRead(path);
        JsonElement Read(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            return JsonSerializer.Deserialize<JsonElement>(stream);
        }
        var version = jar.GetEntry("version.json") ?? throw new InvalidDataException("JAR thiếu version.json. Hãy chọn Minecraft Java có world_version.");
        var palette = new VersionPalette { DataVersion = Read(version).GetProperty("world_version").GetInt32() };
        const string prefix = "assets/minecraft/";
        var cache = new Dictionary<string, (Vector3D Mean, double Variance, double Opacity)>();
        var models = new Dictionary<string, JsonElement>();
        static string Local(string id) => id.StartsWith("minecraft:") ? id[10..] : id;
        IEnumerable<string> ModelIds(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                return node.EnumerateArray().SelectMany(ModelIds);
            if (node.ValueKind != JsonValueKind.Object) return [];
            if (node.TryGetProperty("model", out var model)) return [Local(model.GetString()!)];
            return node.EnumerateObject().SelectMany(p => ModelIds(p.Value));
        }
        foreach (var entry in jar.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            if (!entry.FullName.StartsWith(prefix + "blockstates/") || !entry.FullName.EndsWith(".json")) continue;
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(entry.Name);
            var textures = new HashSet<string>();
            bool fullCube = true;
            foreach (string id in ModelIds(Read(entry)).Distinct())
            {
                var seen = new HashSet<string>();
                var slots = new Dictionary<string, string>();
                string current = id;
                bool cubeModel = false;
                while (seen.Add(current))
                {
                    if (current == "block/cube" || current.StartsWith("block/cube_")) cubeModel = true;
                    if (!models.TryGetValue(current, out var model))
                    {
                        if (jar.GetEntry(prefix + "models/" + current + ".json") is not { } file) break;
                        models[current] = model = Read(file);
                    }
                    if (model.TryGetProperty("textures", out var refs))
                        foreach (var slot in refs.EnumerateObject())
                            slots.TryAdd(slot.Name, Local(slot.Value.GetString()!));
                    if (!model.TryGetProperty("parent", out var parent)) break;
                    current = Local(parent.GetString()!);
                }
                fullCube &= cubeModel;
                foreach (var slot in slots)
                    if (slot.Key != "particle" && slot.Value.StartsWith("block/")) textures.Add(slot.Value);
            }
            if (textures.Count == 0) textures.Add("block/" + name);
            var sum = Vector3D.Zero;
            double squares = 0, opacity = 0;
            int count = 0;
            foreach (var texture in textures)
            {
                if (!cache.TryGetValue(texture, out var stats))
                {
                    if (jar.GetEntry(prefix + "textures/" + texture + ".png") is not { } png) continue;
                    using var stream = png.Open();
                    using var image = new Bitmap(stream);
                    var total = Vector3D.Zero;
                    double mass = 0, energy = 0;
                    for (int y = 0; y < image.Height; y++)
                    for (int x = 0; x < image.Width; x++)
                    {
                        var pixel = image.GetPixel(x, y);
                        if (pixel.A == 0) continue;
                        var lab = MinecraftBlockColors.ToOklab(pixel.R, pixel.G, pixel.B);
                        total += lab * pixel.A;
                        energy += lab.LengthSquared() * pixel.A;
                        mass += pixel.A;
                    }
                    if (mass == 0) continue;
                    var mean = total / mass;
                    cache[texture] = stats = (mean, energy / mass - mean.LengthSquared(), mass / (255d * image.Width * image.Height));
                }
                sum += stats.Mean;
                opacity += stats.Opacity;
                squares += stats.Variance + stats.Mean.LengthSquared();
                count++;
            }
            if (count == 0) continue;
            var color = sum / count;
            // Prefer solid cubes over thin models sharing the same texture.
            double variance = Math.Max(0, squares / count - color.LengthSquared());
            palette.entries.Add((name, color, variance + (fullCube ? 0 : .04), opacity / count));
        }
        if (palette.Count == 0) throw new InvalidDataException("JAR thiếu texture block Minecraft.");
        return palette;
    }
}

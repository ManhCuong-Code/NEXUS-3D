using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Rendering.Domain;

namespace NEXUS3D.Rendering.Services;

// Resolve each distinct block state once, then instance its faces into texture batches.
internal sealed class MinecraftBlockModels(string packRoot, RenderScene scene)
{
    private sealed record Quad(Vector3[] Corners, Vector2[] UV, string Material, Vector3 CullDirection);
    private sealed record Model(List<Quad> Quads, bool Occludes);
    private readonly Dictionary<string, Model> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> documents = new(StringComparer.Ordinal);
    private static readonly string[] Directions = ["down", "up", "north", "south", "west", "east"];

    public RenderVoxelChunk Build(VoxelGrid grid)
    {
        var blocks = new Dictionary<VoxelPosition, Model>();
        foreach (var voxel in grid.Voxels)
        {
            var state = voxel.State;
            if (state is null && grid.Palette.TryGet(voxel.PaletteIndex, out var entry)) state = entry?.State;
            if (state?.IsAir == true) continue;
            state ??= new BlockState("minecraft", "unknown");
            string key = state.GetCanonicalStateKey();
            if (!cache.TryGetValue(key, out var model)) cache[key] = model = ReadModel(state);
            blocks[voxel.Position] = model;
        }

        var batches = new Dictionary<string, Batch>();
        var scale = new Vector3((float)grid.VoxelSize.X, (float)grid.VoxelSize.Y, (float)grid.VoxelSize.Z);
        foreach (var (pos, model) in blocks)
        {
            Vector3 origin = new(pos.X, pos.Y, pos.Z);
            foreach (var quad in model.Quads)
            {
                var d = quad.CullDirection;
                if (d != Vector3.Zero && blocks.TryGetValue(new(pos.X + (int)d.X, pos.Y + (int)d.Y, pos.Z + (int)d.Z), out var neighbor) && neighbor.Occludes)
                    continue;
                if (!batches.TryGetValue(quad.Material, out var batch)) batches[quad.Material] = batch = new Batch();
                batch.Add(quad, origin, scale);
            }
        }
        return new RenderVoxelChunk
        {
            Id = grid.Id.ToString(), VoxelCount = blocks.Count,
            Position = new Vector3(grid.Origin.X, grid.Origin.Y, grid.Origin.Z) * scale,
            SubMeshes = batches.Select(pair => pair.Value.Mesh(pair.Key)).ToList()
        };
    }

    public static RenderVoxelChunk BuildCuboids(VoxelGrid grid)
    {
        var batches = new Dictionary<string, Batch>();
        foreach (var voxel in grid.Voxels)
        {
            var props = voxel.BlockEntity?.Properties;
            Vector3 from = new(voxel.Position.X, voxel.Position.Y, voxel.Position.Z);
            Vector3 size = Vector3.One;
            var transform = Matrix4x4.Identity;
            JsonElement faces = default;
            if (props is not null)
            {
                if (props.TryGetValue("exactPosition", out var position)) from = Vector(position);
                if (props.TryGetValue("size", out var dimensions)) size = Vector(dimensions);
                if (props.TryGetValue("rotation", out var rotation))
                {
                    var angles = Vector(rotation) * (MathF.PI / 180);
                    var pivot = props.TryGetValue("rotationOrigin", out var p) ? Vector(p) : new Vector3(8);
                    var stretch = Vector3.One;
                    if (angles != Vector3.Zero && props.TryGetValue("rescale", out var rescale) && rescale.ValueKind == JsonValueKind.True)
                    {
                        var axis = Vector3.Abs(Vector3.Normalize(angles));
                        float cosine = MathF.Abs(MathF.Cos(angles.Length()));
                        if (cosine > 0.001f) stretch = axis + (Vector3.One - axis) / cosine;
                    }
                    transform = Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateScale(stretch) *
                        Matrix4x4.CreateFromYawPitchRoll(angles.Y, angles.X, angles.Z) * Matrix4x4.CreateTranslation(pivot);
                }
                props.TryGetValue("faces", out faces);
            }
            foreach (string side in Directions)
            {
                JsonElement face = default;
                if (faces.ValueKind == JsonValueKind.Object && !faces.TryGetProperty(side, out face)) continue;
                string material = voxel.MaterialId?.ToString() ?? "default";
                if (face.ValueKind == JsonValueKind.Object && face.TryGetProperty("texture", out var tex) && tex.ValueKind == JsonValueKind.String)
                    material = tex.GetString()!.TrimStart('#');
                if (!batches.TryGetValue(material, out var batch)) batches[material] = batch = new Batch();
                batch.Add(MakeFace(side, from, from + size, face, material, transform, null), Vector3.Zero, new Vector3(16));
            }
        }
        return new RenderVoxelChunk { Id = grid.Id.ToString(), VoxelCount = grid.GetVoxelCount(),
            SubMeshes = batches.Select(pair => pair.Value.Mesh(pair.Key)).ToList() };
    }

    private Model ReadModel(BlockState state)
    {
        var quads = new List<Quad>();
        string id = state.GetFullIdentifier();
        try
        {
            var definition = Json(Asset(id, "blockstates", ".json"));
            if (definition.TryGetProperty("variants", out var variants))
            {
                foreach (var variant in variants.EnumerateObject())
                {
                    if (!variant.Name.Split(',', StringSplitOptions.RemoveEmptyEntries).All(term =>
                    {
                        var parts = term.Split('=', 2);
                        return parts.Length == 2 && state.Properties.GetValueOrDefault(parts[0]) == parts[1];
                    })) continue;
                    AddVariant(variant.Value, state, quads);
                    break;
                }
            }
            if (definition.TryGetProperty("multipart", out var multipart))
                foreach (var part in multipart.EnumerateArray())
                    if (!part.TryGetProperty("when", out var when) || Matches(when, state))
                        AddVariant(part.GetProperty("apply"), state, quads);
            if (quads.Count == 0) throw new InvalidDataException("empty model");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
            FormatException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException or InvalidDataException)
        {
            scene.MissingBlockAssets.Add(id);
            quads.Clear();
            string? fallbackTexture = null;
            if (Regex.IsMatch(state.Namespace, "^[a-z0-9_-]+$") && Regex.IsMatch(state.Name, "^[a-z0-9_-]+$"))
            {
                var file = Asset($"{state.Namespace}:block/{state.Name}", "textures", ".png");
                if (File.Exists(file)) fallbackTexture = file;
            }
            foreach (string side in Directions)
                quads.Add(MakeFace(side, Vector3.Zero, new Vector3(16), default, Material(fallbackTexture, state), Matrix4x4.Identity, side));
        }
        // Cull only behind a full cube with an opaque block material.
        bool full = quads.Count == 6 && BlockMaterialRegistry.GetBlockInfo(state).Transparency == BlockTransparencyKind.Opaque &&
            quads.All(q => q.CullDirection != Vector3.Zero && q.Corners.All(p =>
                (p.X == 0 || p.X == 1) && (p.Y == 0 || p.Y == 1) && (p.Z == 0 || p.Z == 1)));
        return new(quads, full);
    }

    private static bool Matches(JsonElement when, BlockState state) => when.EnumerateObject().All(prop => prop.Name switch
    {
        "OR" => prop.Value.EnumerateArray().Any(item => Matches(item, state)),
        "AND" => prop.Value.EnumerateArray().All(item => Matches(item, state)),
        _ => (prop.Value.GetString() ?? "").Split('|').Contains(state.Properties.GetValueOrDefault(prop.Name))
    });

    private void AddVariant(JsonElement variant, BlockState state, List<Quad> quads)
    {
        if (variant.ValueKind == JsonValueKind.Array) variant = variant[0];
        string? model = variant.GetProperty("model").GetString();
        var textures = new Dictionary<string, string>();
        var visited = new HashSet<string>();
        JsonElement elements = default;
        while (model is not null)
        {
            if (!visited.Add(model) || visited.Count > 64) throw new InvalidDataException("model parent cycle");
            var json = Json(Asset(model, "models", ".json"));
            if (json.TryGetProperty("textures", out var refs))
                foreach (var prop in refs.EnumerateObject()) textures.TryAdd(prop.Name, prop.Value.GetString() ?? "");
            if (elements.ValueKind == JsonValueKind.Undefined && json.TryGetProperty("elements", out var own)) elements = own;
            model = json.TryGetProperty("parent", out var parent) ? parent.GetString() : null;
        }

        Vector3 center = new(8);
        var transform = Matrix4x4.CreateRotationX(-Angle(variant, "x"), center) * Matrix4x4.CreateRotationY(-Angle(variant, "y"), center);
        foreach (var elem in elements.EnumerateArray())
        {
            var from = Vector(elem.GetProperty("from"));
            var to = Vector(elem.GetProperty("to"));
            var elementTransform = Matrix4x4.Identity;
            if (elem.TryGetProperty("rotation", out var rot))
            {
                var axis = rot.GetProperty("axis").GetString() switch { "x" => Vector3.UnitX, "y" => Vector3.UnitY, "z" => Vector3.UnitZ, _ => throw new InvalidDataException() };
                var pivot = Vector(rot.GetProperty("origin"));
                float angle = Angle(rot, "angle");
                var stretch = rot.TryGetProperty("rescale", out var rescale) && rescale.GetBoolean()
                    ? axis + (Vector3.One - axis) / MathF.Cos(angle) : Vector3.One;
                elementTransform = Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateScale(stretch) *
                    Matrix4x4.CreateFromAxisAngle(axis, angle) * Matrix4x4.CreateTranslation(pivot);
            }
            foreach (var face in elem.GetProperty("faces").EnumerateObject())
            {
                var data = face.Value;
                string texture = data.GetProperty("texture").GetString() ?? "";
                for (int i = 0; texture.StartsWith('#') && i <= textures.Count; i++)
                    texture = textures.GetValueOrDefault(texture[1..]) ?? "";
                string? file = string.IsNullOrEmpty(texture) || texture.StartsWith('#') ? null : Asset(texture, "textures", ".png");
                if (!File.Exists(file)) { scene.MissingBlockAssets.Add(state.GetFullIdentifier()); file = null; }
                var quad = MakeFace(face.Name, from, to, data, Material(file, state), elementTransform * transform,
                    data.TryGetProperty("cullface", out var cull) ? cull.GetString() : null);
                if (variant.TryGetProperty("uvlock", out var locked) && locked.ValueKind == JsonValueKind.True)
                    LockUv(face.Name, transform, quad.UV);
                quads.Add(quad);
            }
        }
    }

    private static void LockUv(string side, Matrix4x4 rotation, Vector2[] uv)
    {
        // Quarter-turn blockstate rotations can move the face to a different world axis.
        var (u, v) = FaceAxes(side);
        u = Vector3.TransformNormal(u, rotation);
        v = Vector3.TransformNormal(v, rotation);
        var normal = Vector3.Cross(u, v);
        string target = Directions.MaxBy(face =>
        {
            var axes = FaceAxes(face);
            return Vector3.Dot(normal, Vector3.Cross(axes.U, axes.V));
        })!;
        var world = FaceAxes(target);
        int turns = Vector3.Dot(u, world.U) switch
        {
            > 0.5f => 0,
            < -0.5f => 2,
            _ => Vector3.Dot(u, world.V) > 0 ? 1 : 3
        };
        var original = (Vector2[])uv.Clone();
        for (int i = 0; i < uv.Length; i++) uv[i] = original[(i + turns) % 4];
    }

    private static (Vector3 U, Vector3 V) FaceAxes(string face) => face switch
    {
        "south" => (Vector3.UnitX, Vector3.UnitY), "north" => (-Vector3.UnitX, Vector3.UnitY),
        "east" => (-Vector3.UnitZ, Vector3.UnitY), "west" => (Vector3.UnitZ, Vector3.UnitY),
        "up" => (Vector3.UnitX, -Vector3.UnitZ), _ => (Vector3.UnitX, Vector3.UnitZ)
    };

    private static float Angle(JsonElement e, string key) => e.TryGetProperty(key, out var n) ? n.GetSingle() * MathF.PI / 180 : 0;
    private static Vector3 Vector(JsonElement array) => new(array[0].GetSingle(), array[1].GetSingle(), array[2].GetSingle());

    private string Asset(string id, string kind, string extension)
    {
        var parts = id.Split(':', 2);
        string ns = parts.Length == 2 ? parts[0] : "minecraft";
        string path = parts[^1];
        if (!Regex.IsMatch(ns, "^[a-z0-9_-][a-z0-9_.-]*$") ||
            !Regex.IsMatch(path, "^[a-z0-9_./-]+$") || path.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("invalid resource identifier");
        var file = Path.Combine(packRoot, "assets", ns, kind, path + extension);
        if (kind == "textures" && path.StartsWith("block/") && !File.Exists(file))
        {
            string legacy = Path.Combine(packRoot, "assets", ns, kind, "blocks", path[6..] + extension);
            if (File.Exists(legacy)) return legacy;
            if (ns == "minecraft") return Path.Combine(packRoot, "textures", "blocks", path[6..] + extension);
        }
        return file;
    }

    private JsonElement Json(string file)
    {
        if (documents.TryGetValue(file, out var cached)) return cached;
        using var stream = File.OpenRead(file);
        using var parsed = JsonDocument.Parse(stream);
        return documents[file] = parsed.RootElement.Clone();
    }

    private string Material(string? file, BlockState state)
    {
        string id = file ?? "block:" + state.GetFullIdentifier();
        if (!scene.Materials.ContainsKey(id))
        {
            var info = BlockMaterialRegistry.GetBlockInfo(state);
            scene.Materials[id] = new RenderMaterial(id, info.DisplayName, file is null ? info.Color : Vector4.One,
                Vector4.Zero, Opacity: file is null ? info.Opacity : 1, IsDoubleSided: true, DiffuseTexturePath: file);
        }
        return id;
    }

    private static Quad MakeFace(string side, Vector3 a, Vector3 b, JsonElement data, string mat, Matrix4x4 transform, string? cull)
    {
        // Bottom-left, bottom-right, top-right, top-left as viewed from outside.
        Vector3[] corners = side switch
        {
            "south" => [new(a.X,a.Y,b.Z), new(b.X,a.Y,b.Z), new(b.X,b.Y,b.Z), new(a.X,b.Y,b.Z)],
            "north" => [new(b.X,a.Y,a.Z), new(a.X,a.Y,a.Z), new(a.X,b.Y,a.Z), new(b.X,b.Y,a.Z)],
            "east" => [new(b.X,a.Y,b.Z), new(b.X,a.Y,a.Z), new(b.X,b.Y,a.Z), new(b.X,b.Y,b.Z)],
            "west" => [new(a.X,a.Y,a.Z), new(a.X,a.Y,b.Z), new(a.X,b.Y,b.Z), new(a.X,b.Y,a.Z)],
            "up" => [new(a.X,b.Y,b.Z), new(b.X,b.Y,b.Z), new(b.X,b.Y,a.Z), new(a.X,b.Y,a.Z)],
            "down" => [new(a.X,a.Y,a.Z), new(b.X,a.Y,a.Z), new(b.X,a.Y,b.Z), new(a.X,a.Y,b.Z)],
            _ => throw new InvalidDataException("unknown face")
        };
        Vector4 rect = side switch
        {
            "up" => new(a.X,a.Z,b.X,b.Z), "down" => new(a.X,16-b.Z,b.X,16-a.Z),
            "north" => new(16-b.X,16-b.Y,16-a.X,16-a.Y), "south" => new(a.X,16-b.Y,b.X,16-a.Y),
            "east" => new(16-b.Z,16-b.Y,16-a.Z,16-a.Y), _ => new(a.Z,16-b.Y,b.Z,16-a.Y)
        };
        int shift = 0;
        if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("uv", out var uv)) rect = new(uv[0].GetSingle(), uv[1].GetSingle(), uv[2].GetSingle(), uv[3].GetSingle());
            if (data.TryGetProperty("rotation", out var rotation)) shift = ((rotation.GetInt32() / 90) % 4 + 4) % 4;
        }
        rect /= 16;
        Vector2[] coords = [new(rect.X,1-rect.W), new(rect.Z,1-rect.W), new(rect.Z,1-rect.Y), new(rect.X,1-rect.Y)];
        var dir = cull switch { "up" => Vector3.UnitY, "down" => -Vector3.UnitY, "east" => Vector3.UnitX,
            "west" => -Vector3.UnitX, "south" => Vector3.UnitZ, "north" => -Vector3.UnitZ, _ => Vector3.Zero };
        dir = Vector3.TransformNormal(dir, transform);
        return new(corners.Select(p => Vector3.Transform(p, transform)/16).ToArray(),
            Enumerable.Range(0,4).Select(i => coords[(i+shift)%4]).ToArray(), mat, new(MathF.Round(dir.X),MathF.Round(dir.Y),MathF.Round(dir.Z)));
    }

    private sealed class Batch
    {
        private readonly List<Vector3> positions = [], normals = [];
        private readonly List<Vector2> uv = [];
        private readonly List<int> triangles = [], lines = [];
        public void Add(Quad q, Vector3 origin, Vector3 scale)
        {
            int i = positions.Count;
            foreach (var p in q.Corners) positions.Add((origin + p) * scale);
            var n = Vector3.Cross(positions[i+1]-positions[i], positions[i+2]-positions[i]);
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.Zero;
            normals.AddRange([n,n,n,n]);
            uv.AddRange(q.UV);
            triangles.AddRange([i,i+1,i+2,i,i+2,i+3]);
            lines.AddRange([i,i+1,i+1,i+2,i+2,i+3,i+3,i]);
        }
        public RenderMesh Mesh(string material) => new()
        {
            MaterialId = material, Positions = [..positions], Normals = [..normals], UVs = [..uv],
            Indices = [..triangles], WireframeIndices = [..lines],
            BoundsMin = positions.Aggregate(Vector3.Min), BoundsMax = positions.Aggregate(Vector3.Max)
        };
    }
}

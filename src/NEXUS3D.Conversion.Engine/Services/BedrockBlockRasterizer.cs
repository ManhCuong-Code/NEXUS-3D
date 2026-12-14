using System.Drawing;
using NEXUS3D.Formats.VoxelJson.Models;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.Schematic.BlockStates;

namespace NEXUS3D.Conversion.Engine.Services;

internal static class BedrockBlockRasterizer
{
    private sealed record Surface(Vector3D Origin, Vector3D U, Vector3D V, Vector3D Normal,
        Vector2D Uv, Vector2D Du, Vector2D Dv);

    private sealed record Texture(int Width, int Height, int[] Pixels)
    {
        [System.Runtime.Versioning.SupportedOSPlatform("windows6.1")]
        public static Texture Read(string path)
        {
            using var image = new Bitmap(path);
            var pixels = new int[checked(image.Width * image.Height)];
            var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                for (int row = 0; row < image.Height; row++)
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * image.Width, image.Width);
            }
            finally { image.UnlockBits(data); }
            return new Texture(image.Width, image.Height, pixels);
        }

        public Color GetPixel(int x, int y) => Color.FromArgb(Pixels[y * Width + x]);
    }

    internal static VoxelColor? MaterialColor(string model, string reference)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1) || Path.IsPathRooted(reference) ||
            reference.Contains(':') || string.IsNullOrWhiteSpace(reference)) return null;
        var root = Path.GetDirectoryName(Path.GetFullPath(model))! + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, reference));
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) path += ".png";
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        var face = new Surface(Vector3D.Zero, new(1,0,0), new(0,1,0), new(0,0,1),
            new(0,0), new(1,0), new(0,1));
        var pixel = SampleFace(Texture.Read(path), face, new(.5,.5,0));
        return new VoxelColor(pixel.R / 255d, pixel.G / 255d, pixel.B / 255d, pixel.A / 255d);
    }

    private static Color SampleFace(Texture bitmap, Surface face, Vector3D point)
    {
        var delta = point - face.Origin;
        double u = Vector3D.Dot(delta, face.U) / face.U.LengthSquared();
        double v = Vector3D.Dot(delta, face.V) / face.V.LengthSquared();
        double du = 1 / face.U.Length(), dv = 1 / face.V.Length();
        // Clip the sampling footprint to the current face to avoid bleeding from adjacent atlas tiles.
        double u0 = Math.Clamp(u - du / 2, 0, 1), u1 = Math.Clamp(u + du / 2, 0, 1);
        double v0 = Math.Clamp(v - dv / 2, 0, 1), v1 = Math.Clamp(v + dv / 2, 0, 1);
        // Box UVs and quarter-turn face UVs map this footprint to a texel rectangle.
        var a = face.Uv + face.Du * u0 + face.Dv * v0;
        var bCorner = face.Uv + face.Du * u1 + face.Dv * v1;
        static (double Start, double End) Span(double first, double last, int size)
        {
            double start = Math.Clamp(Math.Min(first, last) * size, 0, size);
            double end = Math.Clamp(Math.Max(first, last) * size, 0, size);
            if (end > start) return (start, end);
            int pixel = Math.Clamp((int)start, 0, size - 1);
            return (pixel, pixel + 1);
        }
        var (left, right) = Span(a.X, bCorner.X, bitmap.Width);
        var (top, bottom) = Span(1 - a.Y, 1 - bCorner.Y, bitmap.Height);
        int x0 = (int)left, y0 = (int)top, x1 = (int)Math.Ceiling(right), y1 = (int)Math.Ceiling(bottom);
        if (x1 == x0 + 1 && y1 == y0 + 1) return bitmap.GetPixel(x0, y0);
        double r = 0, g = 0, b = 0, alpha = 0;
        for (int y = y0; y < y1; y++)
        {
            double height = Math.Min(bottom, y + 1) - Math.Max(top, y);
            for (int x = x0; x < x1; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                double weight = pixel.A * height * (Math.Min(right, x + 1) - Math.Max(left, x));
                alpha += weight;
                r += Linear[pixel.R] * weight;
                g += Linear[pixel.G] * weight;
                b += Linear[pixel.B] * weight;
            }
        }
        if (alpha == 0) return Color.Transparent;
        int Srgb(double sum)
        {
            double c = sum / alpha;
            return (int)Math.Clamp(Math.Round(255 * (c <= .0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - .055)), 0, 255);
        }
        return Color.FromArgb((int)Math.Clamp(Math.Round(alpha / ((right - left) * (bottom - top))), 0, 255), Srgb(r), Srgb(g), Srgb(b));
    }

    private static readonly double[] Linear = Enumerable.Range(0, 256).Select(i =>
        i <= 10 ? i / (255.0 * 12.92) : Math.Pow((i / 255.0 + .055) / 1.055, 2.4)).ToArray();

    internal static string TexturePath(string path) => path.EndsWith(".geo.json", StringComparison.OrdinalIgnoreCase)
        ? path[..^9] + ".png" : Path.ChangeExtension(path, ".png");

    private static string? FindSkin(string path)
    {
        var expected = Path.GetFullPath(TexturePath(path));
        if (File.Exists(expected)) return expected;
        var root = Path.GetDirectoryName(expected)!;
        var folders = new List<string> { root, Path.Combine(root, "skins"), Path.Combine(root, "textures"),
            Path.Combine(root, "textures", "entity"), Path.Combine(root, "textures", "models") };
        var directory = new DirectoryInfo(root);
        if (directory.Parent?.Name.Equals("models", StringComparison.OrdinalIgnoreCase) == true &&
            directory.Parent.Parent is { } pack)
            folders.Add(Path.Combine(pack.FullName, "textures", "entity"));
        foreach (var folder in folders)
        {
            var candidate = Path.Combine(folder, Path.GetFileName(expected));
            if (File.Exists(candidate)) return candidate;
        }
        // A single differently named skin is unambiguous inside a dedicated model folder.
        var images = folders.Take(5).Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.png")).Take(2).ToArray();
        return images.Length == 1 && folders.Skip(1).Take(4).Any(folder => Path.GetDirectoryName(images[0]) == folder)
            ? images[0] : null;
    }

    internal static void Fill(Scene3D scene, string path, double step, int longestEdge, CancellationToken token, Action<string> warn, Func<int, int, int, int, BlockState> match)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        static bool Visible(SceneNode node)
        {
            for (SceneNode? current = node; current != null; current = current.ParentNode)
                if (!current.IsVisible) return false;
            return true;
        }
        string? skin = scene.Materials.Materials
            .Where(m => m.CustomProperties.ContainsKey("diffuseTexture"))
            .Select(m => m.CustomProperties["diffuseTexture"].ToString())
            .FirstOrDefault(p => Path.IsPathFullyQualified(p) && File.Exists(p)) ?? FindSkin(path);
        var bitmap = OperatingSystem.IsWindowsVersionAtLeast(6, 1) && skin != null ? Texture.Read(skin) : null;
        int missingColors = 0;
        var colorCache = new Dictionary<int, BlockState>();
        VoxelGridBounds? fittedBounds = null;
        var grid = new VoxelGrid("Bedrock blocks");
        var origin = Vector3D.Zero;
        if (longestEdge > 0)
        {
            var model = BoundingBox.Empty;
            foreach (var node in scene.Graph.Traverse())
            {
                if (node.Object is not { } cube || !Visible(node) || !cube.Properties.ContainsKey("bedrock.cubeId")) continue;
                var world = node.GetWorldMatrix();
                foreach (var mesh in cube.Meshes)
                foreach (var vertex in mesh.Vertices)
                    model = model.Encapsulate(world.TransformPoint(vertex.Position));
            }
            if (model.IsValid)
            {
                var size = model.Size;
                step = Math.Max(size.X, Math.Max(size.Y, size.Z)) / longestEdge;
                if (!(step > 0)) throw new InvalidDataException("Geometry has no measurable extent.");
                origin = model.Min;
                grid.Origin = new VoxelPosition(checked((int)Math.Floor(origin.X / step)),
                    checked((int)Math.Floor(origin.Y / step)), checked((int)Math.Floor(origin.Z / step)));
                int Cells(double length) => Math.Max(1, (int)Math.Ceiling(length / step - 1e-9));
                fittedBounds = new VoxelGridBounds(VoxelPosition.Zero, new VoxelPosition(Cells(size.X)-1, Cells(size.Y)-1, Cells(size.Z)-1));
                if (Math.Ceiling(size.X / step) * Math.Ceiling(size.Y / step) * Math.Ceiling(size.Z / step) > 16_777_216)
                    throw new InvalidDataException("Choose a smaller schematic size (maximum 16,777,216 cells).");
            }
        }
        SceneObject? owner = null;
        foreach (var node in scene.Graph.Traverse())
        {
            if (node.Object is not { } obj || !obj.Properties.ContainsKey("bedrock.cubeId")) continue;
            if (!Visible(node))
            {
                obj.Meshes.Clear();
                continue;
            }
            owner ??= obj;
            BlockState? exact = null;
            if (obj.Properties.TryGetValue("nexus_block", out var id))
                BlockStateParser.TryParse(id.ToString(), out exact, out _);
            var fallback = new BlockState("minecraft", "stone");
            bool fallbackTransparent = false;
            if (obj.Properties.TryGetValue("color", out var color) && VoxelColor.TryParseHex(color.ToString(), out var rgba))
            {
                fallbackTransparent = rgba.A < .5;
                fallback = match((int)Math.Round(rgba.R * 255),
                    (int)Math.Round(rgba.G * 255), (int)Math.Round(rgba.B * 255), (int)Math.Round(rgba.A * 255));
            }
            else if (exact is null && bitmap is null) missingColors++;
            if (exact is null && bitmap is null && fallbackTransparent) continue;

            foreach (var mesh in obj.Meshes)
            {
                var matrix = node.GetWorldMatrix();
                var verts = mesh.Vertices.Select(v => (matrix.TransformPoint(v.Position) - origin) / step).ToArray();
                var bounds = verts.Aggregate(BoundingBox.Empty, (b, v) => b.Encapsulate(v));
                if (!bounds.IsValid) continue;
                var faces = new List<Surface>();
                foreach (var face in mesh.Faces)
                {
                    var ids = face.VertexIndices;
                    var a = verts[ids[0]];
                    var u = verts[ids[1]] - a;
                    var v = verts[ids[3]] - a;
                    if (u.LengthSquared() < 1e-16 || v.LengthSquared() < 1e-16) continue;
                    var normal = Vector3D.Cross(u, v).Normalize();
                    if (Vector3D.Dot(normal, bounds.Center - a) > 0) normal = -normal;
                    var uv = mesh.Vertices[ids[0]].TexCoord ?? Vector2D.Zero;
                    faces.Add(new Surface(a, u, v, normal, uv,
                        (mesh.Vertices[ids[1]].TexCoord ?? uv) - uv, (mesh.Vertices[ids[3]].TexCoord ?? uv) - uv));
                }
                if (faces.Count == 0) continue;
                int x0 = checked((int)Math.Floor(bounds.Min.X)), x1 = checked((int)Math.Ceiling(bounds.Max.X));
                int y0 = checked((int)Math.Floor(bounds.Min.Y)), y1 = checked((int)Math.Ceiling(bounds.Max.Y));
                int z0 = checked((int)Math.Floor(bounds.Min.Z)), z1 = checked((int)Math.Ceiling(bounds.Max.Z));
                if (((double)x1-x0)*(y1-(double)y0)*(z1-(double)z0) > 16_777_216)
                    throw new InvalidDataException("Cube exceeds the block budget. Increase voxel size.");
                for (int y = y0; y < y1; y++)
                for (int z = z0; z < z1; z++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = x0; x < x1; x++)
                    {
                        var p = new Vector3D(x + .5, y + .5, z + .5);
                        Surface? nearest = null;
                        double best = double.NegativeInfinity;
                        foreach (var face in faces)
                        {
                            double d = Vector3D.Dot(p - face.Origin, face.Normal);
                            if (d > best) { best = d; nearest = face; }
                        }
                        if (nearest is null) continue;
                        if (best > 1e-8)
                        {
                            if (best > .44) continue;
                            int coverage = 0;
                            for (int i = 0; i < 8; i++)
                            {
                                var sample = p + new Vector3D((i & 1) == 0 ? -.25 : .25,
                                    (i & 2) == 0 ? -.25 : .25, (i & 4) == 0 ? -.25 : .25);
                                if (faces.All(f => Vector3D.Dot(sample - f.Origin, f.Normal) <= 1e-8)) coverage++;
                            }
                            if (coverage < 3) continue;
                        }
                        var state = exact ?? fallback;
                        if (exact is null && bitmap != null)
                        {
                            var pixel = SampleFace(bitmap, nearest, p);
                            // At an edge or corner, an equally near face can still cover this block.
                            if (pixel.A < 128)
                            {
                                foreach (var other in faces)
                                {
                                    if (ReferenceEquals(other, nearest) ||
                                        Math.Abs(Vector3D.Dot(p - other.Origin, other.Normal) - best) > 1e-8) continue;
                                    var alternative = SampleFace(bitmap, other, p);
                                    if (alternative.A > pixel.A) pixel = alternative;
                                }
                                if (pixel.A < 128) continue;
                            }
                            int rgbKey = pixel.ToArgb();
                            if (!colorCache.TryGetValue(rgbKey, out state))
                            {
                                state = match(pixel.R, pixel.G, pixel.B, pixel.A);
                                if (colorCache.Count < 65536) colorCache.Add(rgbKey, state);
                            }
                        }
                        grid.SetVoxel(new Voxel(new VoxelPosition(x,y,z), grid.Palette.GetOrAdd(state), state));
                    }
                }
            }
            obj.Meshes.Clear();
        }
        if (missingColors > 0)
            warn($"{missingColors} khối hình thiếu màu và texture, dùng stone. Đặt {Path.GetFileName(TexturePath(path))} cạnh mô hình hoặc trong skins, textures.");
        if (fittedBounds.HasValue) grid.Bounds = fittedBounds.Value;
        owner?.VoxelGrids.Add(grid);
    }
}

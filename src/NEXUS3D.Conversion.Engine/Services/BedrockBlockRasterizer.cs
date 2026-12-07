using System.Drawing;
using System.Globalization;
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

    internal static string TexturePath(string path) => path.EndsWith(".geo.json", StringComparison.OrdinalIgnoreCase)
        ? path[..^9] + ".png" : Path.ChangeExtension(path, ".png");

    internal static void Fill(Scene3D scene, string path, double step, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        string skin = TexturePath(path);
        using var bitmap = OperatingSystem.IsWindowsVersionAtLeast(6, 1) && File.Exists(skin) ? new Bitmap(skin) : null;
        var grid = new VoxelGrid("Bedrock blocks");
        SceneObject? owner = null;
        foreach (var node in scene.Graph.Traverse())
        {
            if (node.Object is not { } obj || !obj.Properties.ContainsKey("bedrock.cubeId") || !node.IsVisible) continue;
            owner ??= obj;
            BlockState? exact = null;
            if (obj.Properties.TryGetValue("nexus_block", out var id))
                BlockStateParser.TryParse(id.ToString(), out exact, out _);
            var fallback = new BlockState("minecraft", "stone");
            if (obj.Properties.TryGetValue("color", out var color) &&
                int.TryParse(color.ToString().TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                fallback = MinecraftBlockColors.Nearest(rgb >> 16 & 255, rgb >> 8 & 255, rgb & 255);

            foreach (var mesh in obj.Meshes)
            {
                var matrix = node.GetWorldMatrix();
                var verts = mesh.Vertices.Select(v => matrix.TransformPoint(v.Position) / step).ToArray();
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
                        if (best > 1e-8 || nearest is null) continue;
                        var state = exact ?? fallback;
                        if (OperatingSystem.IsWindowsVersionAtLeast(6, 1) && exact is null && bitmap != null)
                        {
                            var delta = p - nearest.Origin;
                            var uv = nearest.Uv + nearest.Du * (Vector3D.Dot(delta, nearest.U) / nearest.U.LengthSquared())
                                + nearest.Dv * (Vector3D.Dot(delta, nearest.V) / nearest.V.LengthSquared());
                            var pixel = bitmap.GetPixel(Math.Clamp((int)(uv.X * bitmap.Width), 0, bitmap.Width - 1),
                                Math.Clamp((int)((1 - uv.Y) * bitmap.Height), 0, bitmap.Height - 1));
                            if (pixel.A == 0) continue;
                            state = MinecraftBlockColors.Nearest(pixel.R, pixel.G, pixel.B);
                        }
                        grid.SetVoxel(new Voxel(new VoxelPosition(x,y,z), grid.Palette.GetOrAdd(state), state));
                    }
                }
            }
            obj.Meshes.Clear();
        }
        owner?.VoxelGrids.Add(grid);
    }
}

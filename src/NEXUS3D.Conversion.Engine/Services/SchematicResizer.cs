using System.Text.Json;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.Schematic.Conversion;

namespace NEXUS3D.Conversion.Engine.Services;

internal static class SchematicResizer
{
    // Interpolate occupancy around block centers while retaining discrete Minecraft states.
    private static Voxel? Interpolate(VoxelGrid source, VoxelPosition size, int x, int y, int z,
        int w, int h, int d, Dictionary<int, double> weights)
    {
        double sx = Math.Clamp((x + .5) * size.X / w - .5, 0, size.X - 1);
        double sy = Math.Clamp((y + .5) * size.Y / h - .5, 0, size.Y - 1);
        double sz = Math.Clamp((z + .5) * size.Z / d - .5, 0, size.Z - 1);
        int ix = (int)sx, iy = (int)sy, iz = (int)sz;
        double fx = sx - ix, fy = sy - iy, fz = sz - iz;
        double occupancy = 0, best = 0;
        Voxel? winner = null;
        weights.Clear();
        for (int dz = 0; dz <= 1; dz++)
        for (int dy = 0; dy <= 1; dy++)
        for (int dx = 0; dx <= 1; dx++)
        {
            double weight = (dx == 0 ? 1-fx : fx) * (dy == 0 ? 1-fy : fy) * (dz == 0 ? 1-fz : fz);
            if (weight == 0) continue;
            var pos = source.Bounds.Min + new VoxelPosition(ix+dx,iy+dy,iz+dz);
            if (!source.TryGetVoxel(pos, out var sample) || sample is null || sample.IsAir) continue;
            occupancy += weight;
            double total = weights.GetValueOrDefault(sample.PaletteIndex) + weight;
            weights[sample.PaletteIndex] = total;
            if (total > best) { best = total; winner = sample; }
        }
        if (occupancy < .5 || winner is null) return null;
        var voxel = new Voxel(new VoxelPosition(x,y,z), winner.PaletteIndex, winner.State, winner.MaterialId);
        // Move an entity once, to the destination cell containing its source center.
        var center = new VoxelPosition((int)((x+.5)*size.X/w),(int)((y+.5)*size.Y/h),(int)((z+.5)*size.Z/d));
        if ((int)((center.X+.5)*w/size.X) == x && (int)((center.Y+.5)*h/size.Y) == y &&
            (int)((center.Z+.5)*d/size.Z) == z && source.TryGetVoxel(source.Bounds.Min + center, out var original) &&
            original?.PaletteIndex == winner.PaletteIndex)
            voxel.BlockEntity = original.BlockEntity;
        return voxel;
    }

    public static void Resize(Scene3D scene, int edge, CancellationToken token)
    {
        foreach (var node in scene.Graph.Traverse())
        {
            if (node.Object is not { } obj) continue;
            for (int i = 0; i < obj.VoxelGrids.Count; i++)
            {
                var source = obj.VoxelGrids[i];
                if (!source.Bounds.IsValid) continue;
                var size = source.Bounds.Max - source.Bounds.Min + new VoxelPosition(1, 1, 1);
                int longest = Math.Max(size.X, Math.Max(size.Y, size.Z));
                if (longest == edge) continue;
                int Dimension(int n) => Math.Max(1, (int)Math.Round(n * (double)edge / longest, MidpointRounding.AwayFromZero));
                int w = Dimension(size.X), h = Dimension(size.Y), d = Dimension(size.Z);
                if ((long)w * h * d > 16_777_216) throw new InvalidDataException("Choose a smaller schematic size (maximum 16,777,216 cells).");
                var target = new VoxelGrid(source.Name) { Origin = source.Origin + source.Bounds.Min, Palette = source.Palette };
                var votes = new Dictionary<int, double>();
                for (int y = 0; y < h; y++)
                for (int z = 0; z < d; z++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < w; x++)
                    {
                        if (edge > longest)
                        {
                            var filled = Interpolate(source, size, x, y, z, w, h, d, votes);
                            if (filled is not null) target.SetVoxel(filled);
                            continue;
                        }
                        // Accumulate the volume of each source state inside this destination cell.
                        double x0 = x * (double)size.X / w, x1 = (x + 1) * (double)size.X / w;
                        double y0 = y * (double)size.Y / h, y1 = (y + 1) * (double)size.Y / h;
                        double z0 = z * (double)size.Z / d, z1 = (z + 1) * (double)size.Z / d;
                        votes.Clear();
                        Voxel? winner = null;
                        double best = 0, air = 0;
                        for (int sy = (int)y0; sy < y1; sy++)
                        for (int sz = (int)z0; sz < z1; sz++)
                        for (int sx = (int)x0; sx < x1; sx++)
                        {
                            double volume = (Math.Min(x1, sx + 1) - Math.Max(x0, sx)) *
                                (Math.Min(y1, sy + 1) - Math.Max(y0, sy)) * (Math.Min(z1, sz + 1) - Math.Max(z0, sz));
                            var pos = source.Bounds.Min + new VoxelPosition(sx, sy, sz);
                            if (!source.TryGetVoxel(pos, out var v) || v is null || v.IsAir) { air += volume; continue; }
                            double weight = votes.GetValueOrDefault(v.PaletteIndex) + volume;
                            votes[v.PaletteIndex] = weight;
                            if (weight > best) { best = weight; winner = v; }
                        }
                        if (winner is null || air > (x1-x0) * (y1-y0) * (z1-z0) * 0.5) continue;
                        var dest = new VoxelPosition(x,y,z);
                        var voxel = new Voxel(dest, winner.PaletteIndex, winner.State, winner.MaterialId);
                        var src = winner.Position - source.Bounds.Min;
                        if ((int)((src.X + .5) * w / size.X) == x && (int)((src.Y + .5) * h / size.Y) == y &&
                            (int)((src.Z + .5) * d / size.Z) == z)
                            voxel.BlockEntity = winner.BlockEntity;
                        target.SetVoxel(voxel);
                    }
                }
                target.Bounds = new VoxelGridBounds(VoxelPosition.Zero, new VoxelPosition(w-1,h-1,d-1));
                obj.VoxelGrids[i] = target;
                if (obj.Extensions.TryGetValue(SchematicToSceneConverter.SchematicExtensionNamespace, out var ext))
                {
                    ext.Values["width"] = JsonSerializer.SerializeToElement(w);
                    ext.Values["height"] = JsonSerializer.SerializeToElement(h);
                    ext.Values["length"] = JsonSerializer.SerializeToElement(d);
                }
            }
        }
    }
}

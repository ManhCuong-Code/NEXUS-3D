using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.Schematic.BlockStates;
using NEXUS3D.Formats.VoxelJson.Conversion;
using NEXUS3D.Formats.VoxelJson.Models;

namespace NEXUS3D.Conversion.Engine.Services;

internal static class VoxelJsonBlockColors
{
    public static void Apply(Scene3D scene, string path, CancellationToken token, Action<string> warn, Func<int, int, int, int, BlockState> match)
    {
        var textures = new Dictionary<string, VoxelColor?>();
        int missing = 0;
        var materials = scene.Materials.Materials.ToDictionary(m => m.Id);
        foreach (var node in scene.Graph.Traverse())
        {
            if (node.Object is not { } obj) continue;
            foreach (var grid in obj.VoxelGrids)
            {
                var palette = new VoxelPalette();
                foreach (var voxel in grid.Voxels)
                {
                    token.ThrowIfCancellationRequested();
                    var source = voxel.State;
                    if (source is null && grid.Palette.TryGet(voxel.PaletteIndex, out var entry)) source = entry?.State;
                    if (source is null) continue;
                    // Material, layer and display color describe the JSON record, not Minecraft properties.
                    var explicitId = source.GetFullIdentifier();
                    BlockState state;
                    if ((source.Namespace == "minecraft" || source.IsAir) && BlockStateParser.TryParse(explicitId, out var parsed, out _) && parsed != null)
                    {
                        state = parsed;
                    }
                    else
                    {
                        bool hasColor = VoxelColor.TryParseHex(source.Properties.GetValueOrDefault("color"), out var rgba);
                        double opacity = 1;
                        if (voxel.MaterialId is Guid id && materials.TryGetValue(id, out var material))
                        {
                            opacity = material.Opacity;
                            if (!hasColor && material.CustomProperties.ContainsKey("voxel.hasExplicitColor"))
                            {
                                var c = material.BaseColor;
                                rgba = new VoxelColor(c.R, c.G, c.B, c.A);
                                hasColor = true;
                            }
                            if (!hasColor && material.CustomProperties.TryGetValue("voxel.textureReference", out var texture))
                            {
                                string reference = texture.ToString();
                                if (!textures.TryGetValue(reference, out var average))
                                    textures[reference] = average = BedrockBlockRasterizer.MaterialColor(path, reference);
                                if (average.HasValue)
                                {
                                    rgba = average.Value;
                                    hasColor = true;
                                }
                            }
                        }
                        if (!hasColor && opacity >= .5 && source.Namespace is "voxel" or "nexus") missing++;
                        state = rgba.A * opacity < .5 ? new BlockState("minecraft", "air") :
                            hasColor ? match((int)Math.Round(rgba.R*255),
                                (int)Math.Round(rgba.G*255), (int)Math.Round(rgba.B * 255), (int)Math.Round(rgba.A * opacity * 255)) :
                            source.Namespace is "voxel" or "nexus" ? new BlockState("minecraft", "stone") :
                            BlockStateParser.Parse(explicitId);
                    }
                    voxel.State = state;
                    voxel.PaletteIndex = palette.GetOrAdd(state);
                    if (voxel.BlockEntity?.TypeId == VoxelDataPreserver.BlockEntityTypeId) voxel.BlockEntity = null;
                }
                grid.Palette = palette;
            }
        }
        if (missing > 0) warn($"{missing} voxel thiếu màu và ảnh vật liệu, dùng stone.");
    }
}

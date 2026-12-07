using NEXUS3D.Domain.Voxels;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Exporting;

namespace NEXUS3D.Formats.BedrockGeometry.Conversion;

public static class MinecraftBlockColors
{
    private static readonly (string Name, int Rgb)[] Colors =
    [
        ("white_concrete", 0xcfd5d6), ("orange_concrete", 0xe06100), ("magenta_concrete", 0xa9309f),
        ("light_blue_concrete", 0x2389c6), ("yellow_concrete", 0xf1af15), ("lime_concrete", 0x5ea818),
        ("pink_concrete", 0xd5658e), ("gray_concrete", 0x36393d), ("light_gray_concrete", 0x7d7d73),
        ("cyan_concrete", 0x157788), ("purple_concrete", 0x64209c), ("blue_concrete", 0x2c2e8f),
        ("brown_concrete", 0x603b1f), ("green_concrete", 0x495b24), ("red_concrete", 0x8e2020),
        ("black_concrete", 0x080a0f), ("stone", 0x808080), ("oak_planks", 0xa2824e),
        ("dirt", 0x866043), ("grass_block", 0x719a45), ("sand", 0xdbcfa3), ("snow_block", 0xf7fbfb)
    ];

    private static readonly Vector3D[] PaletteLab = Colors.Select(c =>
        ToOklab(c.Rgb >> 16, (c.Rgb >> 8) & 255, c.Rgb & 255)).ToArray();

    private static Vector3D ToOklab(int r, int g, int b)
    {
        static double Linear(int channel) => channel <= 10 ? channel / 3294.6 : Math.Pow((channel / 255.0 + .055) / 1.055, 2.4);
        double red = Linear(r), green = Linear(g), blue = Linear(b);
        double l = Math.Cbrt(.4122214708 * red + .5363325363 * green + .0514459929 * blue);
        double m = Math.Cbrt(.2119034982 * red + .6806995451 * green + .1073969566 * blue);
        double s = Math.Cbrt(.0883024619 * red + .2817188376 * green + .6299787005 * blue);
        return new Vector3D(.2104542553 * l + .7936177850 * m - .0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + .4505937099 * s,
            .0259040371 * l + .7827717662 * m - .8086757660 * s);
    }

    public const int AtlasSize = 8;

    public static BlockState Nearest(int r, int g, int b)
    {
        var color = ToOklab(r, g, b);
        int best = 0;
        double distance = double.PositiveInfinity;
        for (int i = 0; i < PaletteLab.Length; i++)
        {
            double candidate = (color - PaletteLab[i]).LengthSquared();
            if (candidate < distance) { distance = candidate; best = i; }
        }
        return new BlockState("minecraft", Colors[best].Name);
    }

    public static BedrockCubeUv UvFor(BlockState state)
    {
        int index = Array.FindIndex(Colors, c => c.Name == state.Name);
        if (index < 0)
            index = Array.FindIndex(Colors, c => c.Name.EndsWith("_concrete") &&
                state.Name.StartsWith(c.Name.Replace("_concrete", "_"), StringComparison.Ordinal));
        if (index < 0) index = Array.FindIndex(Colors, c => c.Name == "stone");
        var uv = BedrockCubeUv.CreatePerFaceUv();
        foreach (var face in BedrockCubeUv.StandardFaceNames)
            uv.Faces[face] = new BedrockFaceUv { Uv = new Vector2D(index % AtlasSize, index / AtlasSize), UvSize = new Vector2D(1, 1) };
        return uv;
    }

    public static byte[] Atlas()
    {
        var pixels = new byte[AtlasSize * AtlasSize * 4];
        for (int i = 0; i < Colors.Length; i++)
        {
            int rgb = Colors[i].Rgb;
            pixels[i * 4] = (byte)(rgb >> 16);
            pixels[i * 4 + 1] = (byte)(rgb >> 8);
            pixels[i * 4 + 2] = (byte)rgb;
            pixels[i * 4 + 3] = 255;
        }
        return BedrockTextureAtlasGenerator.EncodeRgbaToPng(pixels, AtlasSize, AtlasSize);
    }
}

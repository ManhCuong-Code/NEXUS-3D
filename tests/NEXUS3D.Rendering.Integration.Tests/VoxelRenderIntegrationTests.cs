using System.IO;
using System.Numerics;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.Schematic.BlockStates;
using NEXUS3D.Formats.Schematic.Common;
using NEXUS3D.Formats.Schematic.Conversion;
using NEXUS3D.Formats.Schematic.Palette;
using NEXUS3D.Formats.VoxelJson.Services;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using Xunit;

namespace NEXUS3D.Rendering.Integration.Tests;

public sealed class VoxelRenderIntegrationTests
{
    private static string GetFixturePath(string fileName)
    {
        string? current = AppContext.BaseDirectory;
        while (current is not null)
        {
            string candidate = Path.Combine(current, "tests", "Fixtures", "Json", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            current = Directory.GetParent(current)?.FullName;
        }
        throw new FileNotFoundException($"Could not locate fixture: {fileName}");
    }

    [Fact]
    public void PackArchiveExtractsOnlyModelAndTextureAssets()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "pack.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create))
            {
                zip.CreateEntry("assets/minecraft/models/block/a.json");
                zip.CreateEntry("textures/blocks/a.png");
                zip.CreateEntry("../assets/minecraft/textures/block/a.png");
                zip.CreateEntry("other.exe");
            }
            var root = BlockPackArchive.ExtractPack(file);
            try
            {
                Assert.True(File.Exists(Path.Combine(root, "assets/minecraft/models/block/a.json")));
                Assert.True(File.Exists(Path.Combine(root, "textures/blocks/a.png")));
                Assert.Equal(2, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            }
            finally { Directory.Delete(root, true); }
        }
        finally { folder.Delete(true); }
    }
    [Fact]
    public void ResourcePackSlabUsesHalfHeightAndReportsMissingTexture()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string assets = Path.Combine(root.FullName, "assets", "minecraft");
            string states = Directory.CreateDirectory(Path.Combine(assets, "blockstates")).FullName;
            string models = Directory.CreateDirectory(Path.Combine(assets, "models", "block")).FullName;
            File.WriteAllText(Path.Combine(states, "test_slab.json"), """{"variants":{"type=bottom":{"model":"block/test"}}}""");
            File.WriteAllText(Path.Combine(models, "test.json"), """
                {"elements":[{"from":[0,0,0],"to":[16,8,16],"faces":{
                 "north":{"texture":"block/missing","uv":[0,8,16,16]}}}]}
                """);
            var palette = new SchematicPalette();
            int id = palette.GetOrAdd(BlockStateParser.Parse("minecraft:test_slab[type=bottom]"));
            var doc = new SchematicDocument { Format = SchematicFormatId.SpongeV2, FormatVersion = 2,
                Dimensions = new SchematicDimensions(1,1,1), Palette = palette, BlockIndices = [id] };
            var (source, _) = new SchematicToSceneConverter().Convert(doc);
            var adapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
            var scene = adapter.Adapt(source, RenderSettings.Default with { BlockResourcePack = root.FullName });
            Assert.Equal(1, scene.TotalVoxels);
            Assert.Equal(2, scene.TotalTriangles);
            Assert.Equal(0.5f, scene.BoundsMax.Y);
            Assert.Contains("minecraft:test_slab", scene.MissingBlockAssets);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OverlappingCuboidsUseExactGeometryInViewport()
    {
        const string json = """{"elements":[{"from":[0.25,0,0],"to":[4,1,1]},{"from":[0.25,0,0],"to":[2,4,1]}]}""";
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var parsed = await new VoxelJsonFormatParser().ReadAsync(input);
        var adapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var preview = adapter.Adapt(parsed.Scene!, RenderSettings.Default);
        Assert.Equal(2, preview.TotalVoxels);
        Assert.Equal(24, preview.TotalTriangles);
        Assert.Equal(new Vector3(0.25f, 0, 0), preview.BoundsMin);
        Assert.Equal(new Vector3(4, 4, 1), preview.BoundsMax);
    }

    [Fact]
    public async Task ParseVoxelJsonToRenderScene_AdaptsVoxelsIntoRenderChunks()
    {
        string path = GetFixturePath("voxel_nexus_v1.json");
        var parser = new VoxelJsonFormatParser();
        var readResult = await parser.ReadFileAsync(path);

        Assert.True(readResult.IsSuccess);
        Assert.NotNull(readResult.Scene);

        var boundsCalc = new BoundingBoxCalculator();
        var texLoader = new TextureLoader();
        var matAdapter = new MaterialRenderAdapter(texLoader);
        var sceneAdapter = new SceneRenderAdapter(matAdapter, boundsCalc);

        var renderScene = sceneAdapter.Adapt(readResult.Scene, RenderSettings.Default);

        Assert.NotNull(renderScene);
        Assert.True(renderScene.TotalTriangles > 0 || renderScene.TotalVoxels > 0);
        Assert.NotEmpty(renderScene.RootNodes);
    }

    [Fact]
    public void SchematicWithNonZeroOffset_ToRenderScene_ComputesOffsetBoundsWithoutDoubleApplication()
    {
        var palette = new SchematicPalette();
        int airIdx = palette.GetOrAdd(BlockStateParser.Parse("minecraft:air"));
        int stoneIdx = palette.GetOrAdd(BlockStateParser.Parse("minecraft:stone"));

        // 4x3x2 schematic with Offset (-10, 64, 5) -> world span [-10..-6, 64..67, 5..7]
        var dims = new SchematicDimensions(4, 3, 2);
        int[] indices = new int[dims.GetCheckedVolume()];
        Array.Fill(indices, stoneIdx);
        indices[0] = airIdx;

        var doc = new SchematicDocument
        {
            Format = SchematicFormatId.SpongeV2,
            FormatVersion = 2,
            DataVersion = 3465,
            Dimensions = dims,
            Offset = new SchematicOffset(-10, 64, 5),
            Palette = palette,
            BlockIndices = indices
        };

        var converter = new SchematicToSceneConverter();
        var (usmScene, _) = converter.Convert(doc);

        var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var renderScene = sceneAdapter.Adapt(usmScene, RenderSettings.Default);

        Assert.Equal(23, renderScene.TotalVoxels);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(renderScene.RootNodes).WorldTransform);
        Assert.Equal(new Vector3(-10, 64, 5), renderScene.BoundsMin);
        Assert.Equal(new Vector3(-6, 67, 7), renderScene.BoundsMax);
    }
}


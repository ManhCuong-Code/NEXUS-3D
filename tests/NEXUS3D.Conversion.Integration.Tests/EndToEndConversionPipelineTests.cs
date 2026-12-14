using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NEXUS3D.Conversion.Abstractions;
using NEXUS3D.Conversion.Abstractions.Interfaces;
using NEXUS3D.Conversion.Abstractions.Models;
using NEXUS3D.Conversion.Batch.DependencyInjection;
using NEXUS3D.Conversion.Engine.DependencyInjection;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Formats.BedrockGeometry.Services;
using NEXUS3D.Formats.Schematic.Services;
using NEXUS3D.Formats.VoxelJson.Services;
using Xunit;

namespace NEXUS3D.Conversion.Integration.Tests;

public sealed class EndToEndConversionPipelineTests : IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IUniversalConversionPipeline _pipeline;
    private readonly IBatchConversionService _batchService;
    private readonly string _tempDirectory;

    public EndToEndConversionPipelineTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "NEXUS3D_Conversion_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);

        var services = new ServiceCollection();

        // Logging
        services.AddLogging(builder => builder.AddProvider(NullLoggerProvider.Instance));

        // Format services (Parsers & Exporters)
        services.AddVoxelJsonFormatServices();
        services.AddBedrockGeometryFormatServices();
        services.AddSchematicFormatServices();

        // Conversion Engine & Batch
        services.AddNexusConversionEngine();
        services.AddNexusBatchConversion();

        _serviceProvider = services.BuildServiceProvider();
        _pipeline = _serviceProvider.GetRequiredService<IUniversalConversionPipeline>();
        _batchService = _serviceProvider.GetRequiredService<IBatchConversionService>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            try
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    private static string GetFixturePath(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        string direct = Path.Combine(Directory.GetCurrentDirectory(), relativePath);
        if (File.Exists(direct))
        {
            return direct;
        }

        throw new FileNotFoundException($"Fixture file not found: '{relativePath}'");
    }

    [Fact]
    public async Task ExportCurrentPose_RotatesChildAroundPivotWithoutConsumingSource()
    {
        string input = Path.Combine(_tempDirectory, "pose.geo.json");
        await File.WriteAllTextAsync(input, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.pose"},
            "bones":[{"name":"root","pivot":[0,0,0]},{"name":"arm","parent":"root","pivot":[2,0,0]},
            {"name":"hand","parent":"arm","pivot":[2,0,0],"cubes":[{"origin":[2,0,0],"size":[4,1,1],"uv":[0,0],"color":"#8E2020"}]}]}]}
            """);
        await using var source = File.OpenRead(input);
        var scene = (await new BedrockGeometryFormatParser().ReadAsync(source)).Scene!;
        var arm = scene.Graph.Traverse().Single(n => n.Name == "arm");
        arm.LocalTransform.Rotation = NEXUS3D.Formats.BedrockGeometry.Conversion.BedrockCoordinateConverter
            .BedrockRotationToUsmQuaternion(new(0, 0, 90));
        string output = Path.Combine(_tempDirectory, "pose.schem");
        var result = await _pipeline.ExecuteAsync(new ConversionRequest(input, output,
            ModelFormatType.BedrockGeometry, ModelFormatType.Schematic,
            Options: new ConversionOptions { SchematicLongestEdge = 4 }) { ViewportPose = scene });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        using var stream = File.OpenRead(output);
        var doc = await new NEXUS3D.Formats.Schematic.Sponge.SpongeSchematicReader().ReadAsync(stream);
        Assert.Equal((1, 4, 1), (doc.Dimensions.Width, doc.Dimensions.Height, doc.Dimensions.Length));
        Assert.All(doc.BlockIndices, index => Assert.Equal("red_concrete", doc.Palette.EntriesByIndex[index].BlockState.Name));
        Assert.Contains(scene.Graph.Traverse(), n => n.Object?.Meshes.Count > 0);
    }

    [Fact]
    public async Task Convert_VoxelJson_To_Schematic_Succeeds()
    {
        string sourceFile = GetFixturePath(Path.Combine("tests", "Fixtures", "Json", "voxel_cuboid_lantern.json"));
        string targetFile = Path.Combine(_tempDirectory, "output_lantern.schem");

        var request = new ConversionRequest(
            SourceFilePath: sourceFile,
            TargetFilePath: targetFile,
            SourceFormat: ModelFormatType.VoxelJson,
            TargetFormat: ModelFormatType.Schematic);

        ConversionResult result = await _pipeline.ExecuteAsync(request);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(File.Exists(targetFile), "Target Schematic file was not created.");
        Assert.True(new FileInfo(targetFile).Length > 0, "Target Schematic file is empty.");
    }

    [Fact]
    public async Task ResizeSchematic_InterpolatesCornerWithoutFillingTheWholeNotch()
    {
        var input = Path.Combine(_tempDirectory, "corner.geo.json");
        await File.WriteAllTextAsync(input, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.corner"},"bones":[{"name":"root","cubes":[
            {"origin":[-2,0,0],"size":[2,1,1],"uv":[0,0]},
            {"origin":[-1,1,0],"size":[1,1,1],"uv":[0,0]}]}]}]}
            """);
        var original = Path.Combine(_tempDirectory, "corner.schem");
        var result = await _pipeline.ExecuteAsync(new ConversionRequest(input, original, ModelFormatType.BedrockGeometry, ModelFormatType.Schematic));
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var enlarged = Path.Combine(_tempDirectory, "corner-8.schem");
        result = await _pipeline.ExecuteAsync(new ConversionRequest(original, enlarged, ModelFormatType.Schematic, ModelFormatType.Schematic,
            Options: new ConversionOptions { SchematicLongestEdge = 8 }));
        Assert.True(result.IsSuccess, result.ErrorMessage);
        using var stream = File.OpenRead(enlarged);
        var doc = await new NEXUS3D.Formats.Schematic.Sponge.SpongeSchematicReader().ReadAsync(stream);
        bool IsAir(int x, int y) => doc.Palette.EntriesByIndex[doc.BlockIndices[x + doc.Dimensions.Width * doc.Dimensions.Length * y]].BlockState.IsAir;
        Assert.False(IsAir(4,4));
        Assert.True(IsAir(7,7));
    }

    [Fact]
    public async Task VoxelJson_SchematicUsesVoxelThenMaterialColorAndPreservesExplicitBlocks()
    {
        string input = Path.Combine(_tempDirectory, "colors.json");
        await File.WriteAllTextAsync(input, """
            {"format":"nexus:voxel_grid_v1","grid":{"dimensions":[4,1,1]},
             "materials":[{"id":"blue","color":"#2C2E8FFF"}],
             "voxels":[{"position":[0,0,0],"materialId":"blue","color":"#8E2020FF"},
                       {"position":[1,0,0],"materialId":"blue"},
                       {"position":[2,0,0],"color":"#8E202000"},
                       {"position":[3,0,0],"voxelType":"minecraft:gold_block","color":"#2C2E8F"}]}
            """);
        var names = await ReadConvertedBlocks(input, ModelFormatType.VoxelJson);
        Assert.Equal(new[] { "red_concrete", "blue_concrete", "air", "gold_block" }, names);
        var resized = await ReadConvertedBlocks(input, ModelFormatType.VoxelJson, 2);
        Assert.Equal(new[] { "red_concrete", "gold_block" }, resized);
    }

    [Fact]
    public async Task Bedrock_ResolvesRgbaWithoutShiftingRgbChannels()
    {
        string input = Path.Combine(_tempDirectory, "colors.geo.json");
        await File.WriteAllTextAsync(input, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.colors"},
            "bones":[{"name":"root","cubes":[{"origin":[-1,0,0],"size":[1,1,1],"color":"#8E2020FF","uv":[0,0]}]}]}]}
            """);
        Assert.Equal(new[] { "red_concrete" }, await ReadConvertedBlocks(input, ModelFormatType.BedrockGeometry));
    }

    private async Task<string[]> ReadConvertedBlocks(string input, ModelFormatType type, int edge = 0)
    {
        string output = Path.Combine(_tempDirectory, "colors.schem");
        var result = await _pipeline.ExecuteAsync(new ConversionRequest(input, output, type, ModelFormatType.Schematic, Options: new ConversionOptions { SchematicLongestEdge = edge }));
        Assert.True(result.IsSuccess, result.ErrorMessage);
        using var stream = File.OpenRead(output);
        var doc = await new NEXUS3D.Formats.Schematic.Sponge.SpongeSchematicReader().ReadAsync(stream);
        return doc.BlockIndices.Select(i => doc.Palette.EntriesByIndex[i].BlockState.Name).ToArray();
    }

    [Fact]
    public async Task ResizeSchematic_UsesTextureFootprintAndRetainsProportions()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return;
        var input = Path.Combine(_tempDirectory, "patch.geo.json");
        await File.WriteAllTextAsync(input, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.patch","texture_width":16,"texture_height":16},
            "bones":[{"name":"root","cubes":[{"origin":[0,0,0],"size":[2,1,1],"uv":{
            "north":{"uv":[0,0],"uv_size":[16,16]},"south":{"uv":[0,0],"uv_size":[16,16]},
            "east":{"uv":[0,0],"uv_size":[16,16]},"west":{"uv":[0,0],"uv_size":[16,16]},
            "up":{"uv":[0,0],"uv_size":[16,16]},"down":{"uv":[0,0],"uv_size":[16,16]}}}]}]}]}
            """);
        using (var png = new System.Drawing.Bitmap(16,16))
        {
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                png.SetPixel(x,y,System.Drawing.Color.FromArgb((x % 2 == 1 && y % 2 == 1) ? 0 : 255,
                    x < 8 ? System.Drawing.Color.FromArgb(142,32,32) : System.Drawing.Color.FromArgb(44,46,143)));
            var skins = Directory.CreateDirectory(Path.Combine(_tempDirectory, "skins"));
            png.Save(Path.Combine(skins.FullName, "patch.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        foreach (int width in new[] { 2, 5, 16 })
        {
            var blocks = await ReadConvertedBlocks(input, ModelFormatType.BedrockGeometry, width);
            Assert.Contains("red_concrete", blocks);
            Assert.Contains("blue_concrete", blocks);
            Assert.DoesNotContain("stone", blocks);
        }
        string output = Path.Combine(_tempDirectory, "original.schem");
        var result = await _pipeline.ExecuteAsync(new ConversionRequest(input, output, ModelFormatType.BedrockGeometry,
            ModelFormatType.Schematic, Options: new ConversionOptions { SchematicLongestEdge = 2 }));
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var reader = new NEXUS3D.Formats.Schematic.Sponge.SpongeSchematicReader();
        foreach (int edge in new[] { 2, 8, 4 })
        {
            if (edge != 2)
            {
                string resized = Path.Combine(_tempDirectory, $"size-{edge}.schem");
                result = await _pipeline.ExecuteAsync(new ConversionRequest(output, resized, ModelFormatType.Schematic,
                    ModelFormatType.Schematic, Options: new ConversionOptions { SchematicLongestEdge = edge }));
                Assert.True(result.IsSuccess, result.ErrorMessage);
                output = resized;
            }
            using var stream = File.OpenRead(output);
            var doc = await reader.ReadAsync(stream);
            Assert.Equal((edge, edge/2, edge/2), (doc.Dimensions.Width,doc.Dimensions.Height,doc.Dimensions.Length));
            for (int i = 0; i < doc.BlockIndices.Length; i++)
                Assert.Equal(i % edge < edge / 2 ? "red_concrete" : "blue_concrete",
                    doc.Palette.EntriesByIndex[doc.BlockIndices[i]].BlockState.Name);
        }
    }

    [Fact]
    public async Task BatchConvert_MultipleModels_Concurrently_SucceedsAll()
    {
        string file1 = GetFixturePath(Path.Combine("tests", "Fixtures", "Json", "voxel_nexus_v1.json"));
        string file2 = GetFixturePath(Path.Combine("tests", "Fixtures", "Json", "voxel_cuboid_lantern.json"));
        string file3 = GetFixturePath(Path.Combine("tests", "Fixtures", "Json", "bedrock_1_16_0_guardian.geo.json"));

        var jobs = new List<ConversionRequest>
        {
            new(file1, Path.Combine(_tempDirectory, "batch_1.geo.json"), ModelFormatType.VoxelJson, ModelFormatType.BedrockGeometry),
            new(file2, Path.Combine(_tempDirectory, "batch_2.schem"), ModelFormatType.VoxelJson, ModelFormatType.Schematic),
            new(file3, Path.Combine(_tempDirectory, "batch_3.schem"), ModelFormatType.BedrockGeometry, ModelFormatType.Schematic),
        };

        var batchRequest = new BatchConversionRequest(jobs, MaxConcurrency: 2, ContinueOnError: true);
        BatchConversionResult batchResult = await _batchService.ConvertBatchAsync(batchRequest);

        Assert.Equal(3, batchResult.TotalJobs);
        Assert.All(batchResult.Results, result => Assert.True(result.IsSuccess, result.ErrorMessage));
        Assert.Equal(0, batchResult.FailedJobs);
        Assert.True(batchResult.TotalDurationMs >= 0);
    }
}

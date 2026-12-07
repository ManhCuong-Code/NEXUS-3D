using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NEXUS3D.App.Bootstrap;
using NEXUS3D.App.ViewModels;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Application.Models;
using NEXUS3D.Application.UseCases;
using NEXUS3D.Conversion.Abstractions.Interfaces;
using NEXUS3D.Conversion.Abstractions.Models;
using NEXUS3D.Conversion.Engine.Services;
using NEXUS3D.Domain.Common;
using NEXUS3D.Domain.Entities;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Infrastructure.Formats;
using NEXUS3D.Rendering.Contracts;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using NEXUS3D.Shared.Results;

namespace NEXUS3D.Integration.Tests;

public sealed class M1FileOpenAndFormatDetectionTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServiceProvider _serviceProvider;

    public M1FileOpenAndFormatDetectionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NEXUS3D_M1_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _serviceProvider = ServiceRegistration.BuildNexusServiceProvider(new DependencyOptions
        {
            CustomAppDataRoot = _tempRoot,
            MinimumLogLevel = LogLevel.Warning
        });
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private static string FindRepoRoot()
    {
        string current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "NEXUS-3D.sln")))
            {
                return current;
            }
            current = Path.GetDirectoryName(current)!;
        }
        throw new InvalidOperationException("Could not find NEXUS-3D.sln");
    }

    private static string CreateGeometry(string dir, string name)
    {
        string path = Path.Combine(dir, name + ".geo.json");
        File.WriteAllText(path, """{"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.box","texture_width":16,"texture_height":16},"bones":[{"name":"root","pivot":[0,0,0],"cubes":[{"origin":[0,0,0],"size":[3,2,1],"uv":[0,0]}]}]}]}""");
        return path;
    }

    [Fact]
    public void BuildNexusServiceProvider_ValidateOnBuildAndScopes_ResolvesAllM1Services()
    {
        Assert.NotNull(_serviceProvider.GetRequiredService<MainWindowViewModel>());
        Assert.NotNull(_serviceProvider.GetRequiredService<ViewportViewModel>());
        Assert.NotNull(_serviceProvider.GetRequiredService<DashboardViewModel>());
        Assert.NotNull(_serviceProvider.GetRequiredService<ConverterViewModel>());
        Assert.NotNull(_serviceProvider.GetRequiredService<IModelLoadingService>());

        var modelParsers = _serviceProvider.GetServices<IModelFormatParser>().ToList();
        var modelExporters = _serviceProvider.GetServices<IModelFormatExporter>().ToList();
        Assert.Contains(modelParsers, p => p.SupportedFormat == ModelFormatType.Schematic);
        Assert.Contains(modelExporters, e => e.TargetFormat == ModelFormatType.Schematic);
    }

    [Fact]
    public void ViewportWorkspaceView_And_FileOpenInspectionWindow_InstantiateOnStaThread()
    {
        Exception? staException = null;

        var staThread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    try
                    {
                        var app = new NEXUS3D.App.App();
                        app.InitializeComponent();
                    }
                    catch (InvalidOperationException) when (System.Windows.Application.Current is not null)
                    {
                        // Another test collection initialized Application.Current concurrently.
                    }
                }

                var vpView = new NEXUS3D.App.Views.ViewportWorkspaceView
                {
                    DataContext = _serviceProvider.GetRequiredService<ViewportViewModel>()
                };
                Assert.NotNull(vpView);

                var report = new FileClassificationReport
                {
                    FilePath = "test.litematic",
                    FileName = "test.litematic",
                    FileSizeBytes = 0,
                    FormattedFileSize = "0 B",
                    FormatDisplayName = "Litematica Schematic (.litematic)",
                    ShortCode = "LITEMATIC",
                    FormatType = ModelFormatType.Schematic,
                    Confidence = ConfidenceLevel.Unsupported
                };
                var inspWin = new NEXUS3D.App.Views.FileOpenInspectionWindow(new FileOpenInspectionViewModel(report));
                Assert.NotNull(inspWin);
                inspWin.Close();
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        Assert.Null(staException);
    }



    [Fact]
    public async Task Objective2_ModelLoadingService_ThreeArgCtorAndCustomPluginLookupWithoutCollisions()
    {
        var registry = new FormatRegistry();
        var descAlpha = new FakePluginDescriptor("ALPHA", ".alpha");
        var descBeta = new FakePluginDescriptor("BETA", ".beta");
        registry.RegisterDescriptor(descAlpha);
        registry.RegisterDescriptor(descBeta);

        // 3-arg constructor compatibility
        var threeArgService = new ModelLoadingService(registry, [], NullLogger<ModelLoadingService>.Instance);
        Assert.NotNull(threeArgService.DetectFormat("sample.schem"));

        // Dynamic provider with two ModelFormatType.Custom plugins (no collision)
        var parserAlpha = new FakePluginParser("ALPHA");
        var parserBeta = new FakePluginParser("BETA");
        var dynamicProvider = new FakeDynamicFormatProvider([parserAlpha, parserBeta]);

        var pluginService = new ModelLoadingService(registry, [], NullLogger<ModelLoadingService>.Instance, dynamicProvider);

        string alphaFile = Path.Combine(_tempRoot, "model.alpha");
        string betaFile = Path.Combine(_tempRoot, "model.beta");
        await File.WriteAllTextAsync(alphaFile, "ALPHA");
        await File.WriteAllTextAsync(betaFile, "BETA");

        var resA = await pluginService.LoadModelAsync(alphaFile);
        var resB = await pluginService.LoadModelAsync(betaFile);

        Assert.True(resA.IsSuccess, resA.ErrorMessage);
        Assert.Equal("ParsedBy:ALPHA", resA.Value!.Name);
        Assert.True(resB.IsSuccess, resB.ErrorMessage);
        Assert.Equal("ParsedBy:BETA", resB.Value!.Name);
    }

    [Fact]
    public async Task Objective3And5_ViewportViewModel_ErrorUxNotificationsTabBadgeAndBedrockSkinPath()
    {
        var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
        var notifications = _serviceProvider.GetRequiredService<INotificationService>();

        // 1. Missing file sets ErrorMessage, HasError, and publishes Error notification
        string missingPath = Path.Combine(_tempRoot, "does_not_exist.schem");
        await viewportVm.LoadFileAsync(missingPath);

        Assert.True(viewportVm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(viewportVm.ErrorMessage));
        Assert.Contains(notifications.GetNotifications(), n =>
            n.Severity == NotificationSeverity.Error && n.SourceModule == "Viewport");

        // DismissErrorCommand clears error
        viewportVm.DismissErrorCommand.Execute(null);
        Assert.False(viewportVm.HasError);
        Assert.True(string.IsNullOrWhiteSpace(viewportVm.ErrorMessage));

        // 2. Load valid Bedrock .geo.json with companion .png skin -> FormatBadge != UNKNOWN & BedrockWorkspace finds skin
        string repoRoot = FindRepoRoot();
        string geoSrc = Path.Combine(repoRoot, "tests", "Fixtures", "Json", "bedrock_1_16_0_guardian.geo.json");
        string bedrockDir = Path.Combine(_tempRoot, "bedrock_skin_test");
        Directory.CreateDirectory(bedrockDir);
        string geoCopy = Path.Combine(bedrockDir, "guardian.geo.json");
        File.Copy(geoSrc, geoCopy);
        File.WriteAllBytes(Path.Combine(bedrockDir, "nexus_guardian.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        await viewportVm.LoadFileAsync(geoCopy);

        Assert.False(viewportVm.HasError);
        Assert.Single(viewportVm.Tabs);
        Assert.NotNull(viewportVm.ActiveTab);
        Assert.NotNull(viewportVm.ActiveTab.FormatDescriptor);
        Assert.Equal(ModelFormatType.BedrockGeometry, viewportVm.ActiveTab.FormatType);
        Assert.NotEqual("UNKNOWN", viewportVm.ActiveTab.FormatBadge);
        Assert.Equal(FormatCategory.BedrockGeometry, viewportVm.ActiveTab.Category);
        Assert.Equal(1, viewportVm.BedrockWorkspace.TexturesFound);
        Assert.False(viewportVm.BedrockWorkspace.HasMissingTextureWarning);

        // 3. Category override is honored when passed to LoadFileAsync
        await viewportVm.LoadFileAsync(geoCopy, categoryOverride: FormatCategory.PolygonMesh);
        Assert.Single(viewportVm.Tabs);
        Assert.Equal(FormatCategory.PolygonMesh, viewportVm.ActiveTab.Category);

        // 4. Malformed .geo.json triggers error banner + notification
        string badGeo = Path.Combine(_tempRoot, "broken.geo.json");
        await File.WriteAllTextAsync(badGeo, "{ not valid json");
        await viewportVm.LoadFileAsync(badGeo);

        Assert.True(viewportVm.HasError);
        Assert.Contains(notifications.GetNotifications(), n =>
            n.Severity == NotificationSeverity.Error && n.SourceModule == "Viewport" && n.Message == viewportVm.ErrorMessage);
    }

    [Fact]
    public async Task Objective3_MainWindowViewModel_MissingAndInvalidFiles_PublishNotificationsAndSetViewportError()
    {
        var mainVm = _serviceProvider.GetRequiredService<MainWindowViewModel>();
        var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
        var notifications = _serviceProvider.GetRequiredService<INotificationService>();

        string missingFile = Path.Combine(_tempRoot, "missing_model.schem");
        await mainVm.LoadModelFileAsync(missingFile);

        Assert.True(viewportVm.HasError);
        Assert.Contains(notifications.GetNotifications(), n =>
            n.Severity == NotificationSeverity.Error && n.Title == "File Not Found");

        string badObj = Path.Combine(_tempRoot, "bad.geo.json");
        await File.WriteAllTextAsync(badObj, "{ invalid");
        await mainVm.LoadModelFileAsync(badObj);

        Assert.True(viewportVm.HasError);
        Assert.Contains(notifications.GetNotifications(), n =>
            n.Severity == NotificationSeverity.Error && n.Title == "Load Error");
    }

    [Fact]
    public async Task Objective4_PlainJsonBedrockLargePrefix_StreamSniffingFallbackIsolationMultiDotAndBatch()
    {
        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var classifier = _serviceProvider.GetRequiredService<IFileClassificationService>();
        var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();

        // 1. Plain .json Bedrock (>5000 chars before geometry key)
        string padding = new string('a', 5500);
        string plainBedrockJson = $$"""
        {
          "format_version": "1.16.0",
          "__metadata": "{{padding}}",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.m1_test", "texture_width": 16, "texture_height": 16 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ]
                }
              ]
            }
          ]
        }
        """;

        string plainJsonPath = Path.Combine(_tempRoot, "entity.plain.json");
        await File.WriteAllTextAsync(plainJsonPath, plainBedrockJson);

        Assert.Equal(ModelFormatType.BedrockGeometry, loader.DetectFormat(plainJsonPath)?.FormatType);
        var clsReport = classifier.ClassifyFile(plainJsonPath);
        Assert.Equal(ModelFormatType.BedrockGeometry, clsReport.FormatType);
        Assert.Equal(FormatCategory.BedrockGeometry, clsReport.Category);
        Assert.Equal(ConfidenceLevel.Definite, clsReport.Confidence);

        // Viewport routing routes plain .json Bedrock to BedrockGeometry workspace
        await viewportVm.LoadFileAsync(plainJsonPath);
        Assert.Equal(FormatCategory.BedrockGeometry, viewportVm.ActiveTab?.Category);

        // 2. LoadModelFromStreamAsync on plain .json Bedrock (seekable & non-seekable)
        using (var seekable = new MemoryStream(Encoding.UTF8.GetBytes(plainBedrockJson)))
        {
            var streamRes = await loader.LoadModelFromStreamAsync(seekable, "streamed.json");
            Assert.True(streamRes.IsSuccess, streamRes.ErrorMessage);
            Assert.True(seekable.CanRead);
            Assert.NotEmpty(streamRes.Value!.Skeletons);
        }

        using (var inner = new MemoryStream(Encoding.UTF8.GetBytes(plainBedrockJson)))
        using (var nonSeekable = new NonSeekableReadStream(inner))
        {
            var streamRes = await loader.LoadModelFromStreamAsync(nonSeekable, "streamed_nonseekable.json");
            Assert.True(streamRes.IsSuccess, streamRes.ErrorMessage);
            Assert.False(nonSeekable.WasDisposed);
            Assert.NotEmpty(streamRes.Value!.Skeletons);
        }

        // 3. Malformed .geo.json and .voxel.json preserve original error (NO alternate JSON fallback)
        string malformedGeo = Path.Combine(_tempRoot, "malformed.geo.json");
        await File.WriteAllTextAsync(malformedGeo, """{ "format": "nexus:voxel_grid_v1", "grid": { "size": [1,1,1], "palette": ["minecraft:stone"], "voxels": [] } }""");
        var geoErr = await loader.LoadModelAsync(malformedGeo);
        Assert.True(geoErr.IsFailure, "Malformed .geo.json (even containing valid VoxelJson) must NOT fall back to VoxelJson parser.");

        string malformedVoxel = Path.Combine(_tempRoot, "malformed.voxel.json");
        await File.WriteAllTextAsync(malformedVoxel, """{ "format_version": "1.16.0", "minecraft:geometry": [ { "description": { "identifier": "geometry.x" }, "bones": [ { "name": "root", "cubes": [ { "origin": [0,0,0], "size": [1,1,1] } ] } ] } ] }""");
        var voxelErr = await loader.LoadModelAsync(malformedVoxel);
        Assert.True(voxelErr.IsFailure, "Malformed .voxel.json (even containing valid Bedrock) must NOT fall back to Bedrock parser.");

        // 4. Ambiguous JSON classification
        string ambiguousPath = Path.Combine(_tempRoot, "ambiguous.json");
        await File.WriteAllTextAsync(ambiguousPath, """{ "foo": 123 }""");
        var ambReport = classifier.ClassifyFile(ambiguousPath);
        Assert.Equal(ConfidenceLevel.Ambiguous, ambReport.Confidence);
        Assert.Equal(FormatCategory.Unknown, ambReport.Category);
        Assert.True(ambReport.CanOpen);

        // 5. Multi-dot filename matrix
        foreach (var (name, expected) in new (string, ModelFormatType)[]
        {
            ("my.house.v2.schem", ModelFormatType.Schematic),
            ("my.house.v2.schematic", ModelFormatType.Schematic),
            ("foo.bar.schem", ModelFormatType.Schematic),
            ("foo.bar.geo.json", ModelFormatType.BedrockGeometry),
            ("foo.bar.voxel.json", ModelFormatType.VoxelJson)
        })
        {
            Assert.Equal(expected, loader.DetectFormat(name)?.FormatType);
        }

        // 6. BatchProcessingService + BatchWorker on plain .json Bedrock -> OBJ
        var batchService = _serviceProvider.GetRequiredService<IBatchProcessingService>();
        string batchOutDir = Path.Combine(_tempRoot, "batch_out");
        var job = await batchService.CreateJobAsync(new BatchJobRequest(
            JobName: "M1-BedrockPlainJson",
            InputFiles: [plainJsonPath],
            OutputDirectory: batchOutDir,
            TargetFormat: ModelFormatType.Schematic));

        Assert.Single(job.Items);
        Assert.Equal(ModelFormatType.BedrockGeometry, job.Items[0].SourceFormat);

        var batchResult = await batchService.StartJobAsync(job.JobId);
        Assert.Equal(1, batchResult.SucceededFiles);
        Assert.True(File.Exists(job.Items[0].TargetFilePath));
    }

    [Fact]
    public async Task Objective5_LitematicAndMcpack_RejectedCleanlyAtClassificationAndImport()
    {
        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var classifier = _serviceProvider.GetRequiredService<IFileClassificationService>();

        string litematicPath = Path.Combine(_tempRoot, "castle.litematic");
        string mcpackPath = Path.Combine(_tempRoot, "pack.mcpack");
        await File.WriteAllBytesAsync(litematicPath, [0x1F, 0x8B, 0x08, 0x00]);
        await File.WriteAllBytesAsync(mcpackPath, [0x50, 0x4B, 0x03, 0x04]);

        var litReport = classifier.ClassifyFile(litematicPath);
        Assert.Equal(ConfidenceLevel.Unsupported, litReport.Confidence);
        Assert.False(litReport.CanOpen);

        var mcReport = classifier.ClassifyFile(mcpackPath);
        Assert.Equal(ConfidenceLevel.Unsupported, mcReport.Confidence);
        Assert.False(mcReport.CanOpen);

        var litLoad = await loader.LoadModelAsync(litematicPath);
        Assert.True(litLoad.IsFailure);
        Assert.Equal("UNSUPPORTED_IMPORT", litLoad.ErrorCode);

        var mcLoad = await loader.LoadModelAsync(mcpackPath);
        Assert.True(mcLoad.IsFailure);
        Assert.Equal("UNSUPPORTED_IMPORT", mcLoad.ErrorCode);

        using var ms = new MemoryStream([0x50, 0x4B, 0x03, 0x04]);
        var streamLoad = await loader.LoadModelFromStreamAsync(ms, "pack.mcpack");
        Assert.True(streamLoad.IsFailure);
        Assert.Equal("UNSUPPORTED_IMPORT", streamLoad.ErrorCode);
    }

    [Fact]
    public async Task Regression_Utf16LeAndBeBomJson_LoadAndConvertEndToEnd()
    {
        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var classifier = _serviceProvider.GetRequiredService<IFileClassificationService>();
        var pipeline = _serviceProvider.GetRequiredService<IUniversalConversionPipeline>();

        string bedrockJson = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.utf16_test", "texture_width": 16, "texture_height": 16 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ]
                }
              ]
            }
          ]
        }
        """;

        string voxelJson = """
        {
          "format": "nexus:voxel_grid_v1",
          "grid": {
            "dimensions": [4, 4, 4],
            "origin": [0, 0, 0],
            "voxelSize": [1, 1, 1]
          },
          "voxels": [
            {
              "name": "stone_block",
              "position": [0, 0, 0],
              "size": [1, 1, 1]
            }
          ]
        }
        """;

        byte[] EncodeWithBom(string text, Encoding encoding) =>
            [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

        byte[] bedrockUtf16Le = EncodeWithBom(bedrockJson, Encoding.Unicode);
        byte[] bedrockUtf16Be = EncodeWithBom(bedrockJson, Encoding.BigEndianUnicode);
        byte[] voxelUtf16Le = EncodeWithBom(voxelJson, Encoding.Unicode);
        byte[] voxelUtf16Be = EncodeWithBom(voxelJson, Encoding.BigEndianUnicode);

        // 1. File-based LoadModelAsync: UTF-16 LE & BE for plain .json, .geo.json, .voxel.json
        string lePlainBedrockPath = Path.Combine(_tempRoot, "utf16le_bedrock.json");
        string beGeoPath = Path.Combine(_tempRoot, "utf16be_bedrock.geo.json");
        string leVoxelPath = Path.Combine(_tempRoot, "utf16le_voxel.json");
        string beVoxelPath = Path.Combine(_tempRoot, "utf16be_voxel.voxel.json");

        await File.WriteAllBytesAsync(lePlainBedrockPath, bedrockUtf16Le);
        await File.WriteAllBytesAsync(beGeoPath, bedrockUtf16Be);
        await File.WriteAllBytesAsync(leVoxelPath, voxelUtf16Le);
        await File.WriteAllBytesAsync(beVoxelPath, voxelUtf16Be);

        Assert.Equal(ModelFormatType.BedrockGeometry, classifier.ClassifyFile(lePlainBedrockPath).FormatType);
        Assert.Equal(ModelFormatType.VoxelJson, classifier.ClassifyFile(leVoxelPath).FormatType);

        var r1 = await loader.LoadModelAsync(lePlainBedrockPath);
        Assert.True(r1.IsSuccess, r1.ErrorMessage);
        Assert.NotEmpty(r1.Value!.Skeletons);

        var r2 = await loader.LoadModelAsync(beGeoPath);
        Assert.True(r2.IsSuccess, r2.ErrorMessage);
        Assert.NotEmpty(r2.Value!.Skeletons);

        var r3 = await loader.LoadModelAsync(leVoxelPath);
        Assert.True(r3.IsSuccess, r3.ErrorMessage);

        var r4 = await loader.LoadModelAsync(beVoxelPath);
        Assert.True(r4.IsSuccess, r4.ErrorMessage);

        // 2. LoadModelFromStreamAsync: seekable with non-zero initial Position + non-seekable (for plain .json AND .geo.json)
        byte[] prefixGarbage = Enumerable.Repeat((byte)'#', 64).ToArray();
        using (var seekableWithOffset = new MemoryStream([.. prefixGarbage, .. bedrockUtf16Le]))
        {
            seekableWithOffset.Position = prefixGarbage.Length;
            var sRes = await loader.LoadModelFromStreamAsync(seekableWithOffset, "offset_utf16le.json");
            Assert.True(sRes.IsSuccess, sRes.ErrorMessage);
            Assert.True(seekableWithOffset.CanRead);
        }

        using (var innerPlain = new MemoryStream(bedrockUtf16Be))
        using (var nonSeekablePlain = new NonSeekableReadStream(innerPlain))
        {
            var sRes = await loader.LoadModelFromStreamAsync(nonSeekablePlain, "stream_utf16be.json");
            Assert.True(sRes.IsSuccess, sRes.ErrorMessage);
            Assert.False(nonSeekablePlain.WasDisposed);
        }

        using (var innerGeo = new MemoryStream(bedrockUtf16Be))
        using (var nonSeekableGeo = new NonSeekableReadStream(innerGeo))
        {
            var sRes = await loader.LoadModelFromStreamAsync(nonSeekableGeo, "stream_utf16be.geo.json");
            Assert.True(sRes.IsSuccess, sRes.ErrorMessage);
            Assert.False(nonSeekableGeo.WasDisposed);
        }

        using (var innerVox = new MemoryStream(voxelUtf16Le))
        using (var nonSeekableVox = new NonSeekableReadStream(innerVox))
        {
            var sRes = await loader.LoadModelFromStreamAsync(nonSeekableVox, "stream_utf16le.voxel.json");
            Assert.True(sRes.IsSuccess, sRes.ErrorMessage);
            Assert.False(nonSeekableVox.WasDisposed);
        }

        // 3. UniversalConversionPipeline.ExecuteAsync: UTF-16 LE plain .json and UTF-16 BE .geo.json -> .schem
        string objOut1 = Path.Combine(_tempRoot, "utf16le_bedrock.schem");
        var conv1 = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: lePlainBedrockPath,
            TargetFilePath: objOut1,
            SourceFormat: ModelFormatType.Unknown,
            TargetFormat: ModelFormatType.Schematic));
        Assert.True(conv1.IsSuccess, conv1.ErrorMessage);
        Assert.True(File.Exists(objOut1));

        string objOut2 = Path.Combine(_tempRoot, "utf16be_geo.schem");
        var conv2 = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: beGeoPath,
            TargetFilePath: objOut2,
            SourceFormat: ModelFormatType.BedrockGeometry,
            TargetFormat: ModelFormatType.Schematic));
        Assert.True(conv2.IsSuccess, conv2.ErrorMessage);
        Assert.True(File.Exists(objOut2));
    }

    [Fact]
    public async Task Regression_CustomPluginSubstringCollision_AvoidsBuiltInAndOtherPluginCollisions()
    {
        var builtInParsers = _serviceProvider.GetServices<IFormatParser>().ToList();
        var builtInExporters = _serviceProvider.GetServices<IFormatExporter>().ToList();

        var registry = new FormatRegistry(_serviceProvider.GetRequiredService<IFormatRegistry>().GetAllFormats());
        var descVox = new FakePluginDescriptor("VOX", ".pvox", supportsExport: true);
        var descRaw = new FakePluginDescriptor("RAW", ".praw", supportsExport: true);
        var descRawVox = new FakePluginDescriptor("RAWVOX", ".rawvox", supportsExport: true);
        registry.RegisterDescriptor(descVox);
        registry.RegisterDescriptor(descRaw);
        registry.RegisterDescriptor(descRawVox);

        var parserProbeVox = new FakePluginParser("probe:vox");
        var parserRawVox = new FakeRawOnlyParser("RAWVOX");
        var parserCustomRaw = new FakePluginParser("custom:raw");

        var exporterProbeVox = new FakePluginExporter("probe:vox");
        var exporterRawVox = new FakeRawOnlyExporter("RAWVOX");
        var exporterCustomRaw = new FakePluginExporter("custom:raw");

        // Register RAWVOX *before* custom:raw to verify delimited token priority is order-independent
        var dynamicProvider = new FakeDynamicFormatProvider(
            [parserRawVox, parserProbeVox, parserCustomRaw],
            [exporterRawVox, exporterProbeVox, exporterCustomRaw]);

        var loader = new ModelLoadingService(
            registry,
            builtInParsers,
            NullLogger<ModelLoadingService>.Instance,
            dynamicProvider);

        string pvoxFile = Path.Combine(_tempRoot, "model.pvox");
        string prawFile = Path.Combine(_tempRoot, "model.praw");
        string rawvoxFile = Path.Combine(_tempRoot, "model.rawvox");
        await File.WriteAllTextAsync(pvoxFile, "PVOX_DATA");
        await File.WriteAllTextAsync(prawFile, "PRAW_DATA");
        await File.WriteAllTextAsync(rawvoxFile, "RAWVOX_DATA");

        // 1. ModelLoadingService: "VOX" / "probe:vox" must NOT collide with built-in VoxelJsonParser ("voxel:json")
        var resVox = await loader.LoadModelAsync(pvoxFile);
        Assert.True(resVox.IsSuccess, resVox.ErrorMessage);
        Assert.Equal("ParsedBy:probe:vox", resVox.Value!.Name);

        // 2. ModelLoadingService: "RAW" / "custom:raw" must NOT collide with "RAWVOX" even when RAWVOX is first
        var resRaw = await loader.LoadModelAsync(prawFile);
        Assert.True(resRaw.IsSuccess, resRaw.ErrorMessage);
        Assert.Equal("ParsedBy:custom:raw", resRaw.Value!.Name);

        var resRawVox = await loader.LoadModelAsync(rawvoxFile);
        Assert.True(resRawVox.IsSuccess, resRawVox.ErrorMessage);
        Assert.Equal("ParsedBy:RAWVOX", resRawVox.Value!.Name);

        // 3. UniversalConversionPipeline: ResolveParser AND ResolveExporter both avoid collisions
        var pipeline = new UniversalConversionPipeline(
            builtInParsers,
            builtInExporters,
            _serviceProvider.GetRequiredService<IConversionPlanner>(),
            _serviceProvider.GetRequiredService<NEXUS3D.Conversion.Abstractions.Interfaces.ICoordinateConverter>(),
            _serviceProvider.GetRequiredService<IVoxelToMeshConverter>(),
            _serviceProvider.GetRequiredService<IMeshToVoxelConverter>(),
            _serviceProvider.GetRequiredService<IBedrockCubeToMeshConverter>(),
            _serviceProvider.GetRequiredService<IPolygonTriangulator>(),
            _serviceProvider.GetRequiredService<IMaterialMappingService>(),
            _serviceProvider.GetRequiredService<IDataLossAnalyzer>(),
            NullLogger<UniversalConversionPipeline>.Instance,
            dynamicProvider,
            registry);

        string outObjFromPvox = Path.Combine(_tempRoot, "from_pvox.schem");
        var convPvoxToObj = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: pvoxFile,
            TargetFilePath: outObjFromPvox,
            SourceFormat: ModelFormatType.Custom,
            TargetFormat: ModelFormatType.Schematic));
        Assert.True(convPvoxToObj.IsSuccess, convPvoxToObj.ErrorMessage);

        string outPrawFromPvox = Path.Combine(_tempRoot, "from_pvox.praw");
        var convPvoxToPraw = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: pvoxFile,
            TargetFilePath: outPrawFromPvox,
            SourceFormat: ModelFormatType.Custom,
            TargetFormat: ModelFormatType.Custom));
        Assert.True(convPvoxToPraw.IsSuccess, convPvoxToPraw.ErrorMessage);
        Assert.Equal("ExportedBy:custom:raw", await File.ReadAllTextAsync(outPrawFromPvox));

        string outPvoxFromPraw = Path.Combine(_tempRoot, "from_praw.pvox");
        var convPrawToPvox = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: prawFile,
            TargetFilePath: outPvoxFromPraw,
            SourceFormat: ModelFormatType.Custom,
            TargetFormat: ModelFormatType.Custom));
        Assert.True(convPrawToPvox.IsSuccess, convPrawToPvox.ErrorMessage);
        Assert.Equal("ExportedBy:probe:vox", await File.ReadAllTextAsync(outPvoxFromPraw));
    }

    [Fact]
    public async Task Regression_MainWindowViewModel_AsyncYieldingRenderService_UpdatesModelDimensions()
    {
        string appDataRoot = Path.Combine(_tempRoot, "async_render_appdata");
        Directory.CreateDirectory(appDataRoot);

        var services = new ServiceCollection();
        services.AddNexus3DServices(new DependencyOptions
        {
            CustomAppDataRoot = appDataRoot,
            MinimumLogLevel = LogLevel.Warning
        });
        services.AddSingleton<IRenderService>(sp => new AsyncYieldingRenderService(
            new RenderService(
                sp.GetRequiredService<IRenderSceneAdapter>(),
                sp.GetRequiredService<ICameraService>(),
                sp.GetRequiredService<IBoundingBoxCalculator>()),
            delayMs: 50));

        await using var sp = services.BuildServiceProvider();

        string objDir = Path.Combine(_tempRoot, "async_render_obj");
        Directory.CreateDirectory(objDir);
        var objPath = CreateGeometry(objDir, "async_quad");

        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var viewportVm = sp.GetRequiredService<ViewportViewModel>();

        await mainVm.LoadModelFileAsync(objPath);

        Assert.NotNull(viewportVm.Scene);
        Assert.False(viewportVm.HasError);
        var bounds = viewportVm.Scene.BoundsSize;
        string expectedDimensions = $"{bounds.X:F1} × {bounds.Y:F1} × {bounds.Z:F1}";
        Assert.NotEqual("0 × 0 × 0", mainVm.ModelDimensions);
        Assert.Equal(expectedDimensions, mainVm.ModelDimensions);
    }

    [Fact]
    public async Task Regression_UniversalConversionPipeline_UnknownSourceFormat_Utf16LeAndBeGeoAndVoxelJson_ConvertsToSchematic()
    {
        var pipeline = _serviceProvider.GetRequiredService<IUniversalConversionPipeline>();
        var pipelineWithoutRegistry = new UniversalConversionPipeline(
            _serviceProvider.GetServices<IFormatParser>(),
            _serviceProvider.GetServices<IFormatExporter>(),
            _serviceProvider.GetRequiredService<IConversionPlanner>(),
            _serviceProvider.GetRequiredService<NEXUS3D.Conversion.Abstractions.Interfaces.ICoordinateConverter>(),
            _serviceProvider.GetRequiredService<IVoxelToMeshConverter>(),
            _serviceProvider.GetRequiredService<IMeshToVoxelConverter>(),
            _serviceProvider.GetRequiredService<IBedrockCubeToMeshConverter>(),
            _serviceProvider.GetRequiredService<IPolygonTriangulator>(),
            _serviceProvider.GetRequiredService<IMaterialMappingService>(),
            _serviceProvider.GetRequiredService<IDataLossAnalyzer>(),
            NullLogger<UniversalConversionPipeline>.Instance,
            dynamicFormatProvider: null,
            formatRegistry: null);

        string bedrockJson = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.utf16_unknown_test", "texture_width": 16, "texture_height": 16 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ]
                }
              ]
            }
          ]
        }
        """;

        string voxelJson = """
        {
          "format": "nexus:voxel_grid_v1",
          "grid": {
            "dimensions": [4, 4, 4],
            "origin": [0, 0, 0],
            "voxelSize": [1, 1, 1]
          },
          "voxels": [
            {
              "name": "stone_block",
              "position": [0, 0, 0],
              "size": [1, 1, 1]
            }
          ]
        }
        """;

        byte[] EncodeWithBom(string text, Encoding encoding) =>
            [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

        var cases = new[]
        {
            ("multi.dot.le.geo.json", EncodeWithBom(bedrockJson, Encoding.Unicode), "geo_le.schem", ModelFormatType.BedrockGeometry),
            ("multi.dot.be.geo.json", EncodeWithBom(bedrockJson, Encoding.BigEndianUnicode), "geo_be.schem", ModelFormatType.BedrockGeometry),
            ("multi.dot.le.voxel.json", EncodeWithBom(voxelJson, Encoding.Unicode), "voxel_le.schem", ModelFormatType.VoxelJson),
            ("multi.dot.be.voxel.json", EncodeWithBom(voxelJson, Encoding.BigEndianUnicode), "voxel_be.schem", ModelFormatType.VoxelJson)
        };

        foreach (var (srcName, payload, outName, expectedFormat) in cases)
        {
            string srcPath = Path.Combine(_tempRoot, srcName);
            string outPath = Path.Combine(_tempRoot, outName);
            await File.WriteAllBytesAsync(srcPath, payload);

            var conv = await pipeline.ExecuteAsync(new ConversionRequest(
                SourceFilePath: srcPath,
                TargetFilePath: outPath,
                SourceFormat: ModelFormatType.Unknown,
                TargetFormat: ModelFormatType.Schematic));

            Assert.True(conv.IsSuccess, $"{srcName} failed: {conv.ErrorCode} {conv.ErrorMessage}");
            Assert.Equal(expectedFormat, conv.SourceFormat);
            Assert.True(File.Exists(outPath));
            Assert.Equal(0x1f, (await File.ReadAllBytesAsync(outPath))[0]);
        }

        // Also verify fallback when UniversalConversionPipeline is constructed with formatRegistry == null
        string noRegOut = Path.Combine(_tempRoot, "noreg_geo_le.schem");
        var noRegConv = await pipelineWithoutRegistry.ExecuteAsync(new ConversionRequest(
            SourceFilePath: Path.Combine(_tempRoot, "multi.dot.le.geo.json"),
            TargetFilePath: noRegOut,
            SourceFormat: ModelFormatType.Unknown,
            TargetFormat: ModelFormatType.Schematic));
        Assert.True(noRegConv.IsSuccess, noRegConv.ErrorMessage);
        Assert.Equal(0x1f, (await File.ReadAllBytesAsync(noRegOut))[0]);
    }

    [Fact]
    public async Task Regression_MainWindowViewModel_RenderFailureAfterValidLoad_ClearsStaleSceneAndReportsError()
    {
        string appDataRoot = Path.Combine(_tempRoot, "render_fail_appdata");
        Directory.CreateDirectory(appDataRoot);

        ConditionalFailingRenderService? renderService = null;
        var services = new ServiceCollection();
        services.AddNexus3DServices(new DependencyOptions
        {
            CustomAppDataRoot = appDataRoot,
            MinimumLogLevel = LogLevel.Warning
        });
        services.AddSingleton<IRenderService>(sp =>
        {
            renderService = new ConditionalFailingRenderService(
                new RenderService(
                    sp.GetRequiredService<IRenderSceneAdapter>(),
                    sp.GetRequiredService<ICameraService>(),
                    sp.GetRequiredService<IBoundingBoxCalculator>()),
                delayMs: 30);
            return renderService;
        });

        await using var sp = services.BuildServiceProvider();

        string objDir = Path.Combine(_tempRoot, "render_fail_obj");
        Directory.CreateDirectory(objDir);
        var firstObjPath = CreateGeometry(objDir, "valid_first");
        string secondObjPath = CreateGeometry(objDir, "failing_second");

        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var viewportVm = sp.GetRequiredService<ViewportViewModel>();
        var notifications = sp.GetRequiredService<INotificationService>();

        // 1. Load valid first model
        await mainVm.LoadModelFileAsync(firstObjPath);
        Assert.False(viewportVm.HasError);
        Assert.NotNull(viewportVm.Scene);
        Assert.Equal("3.0 × 2.0 × 1.0", mainVm.ModelDimensions);
        Assert.Single(notifications.GetNotifications(), n => n.Title == "Model Loaded");

        // 2. Subsequent load where IRenderService.LoadSceneAsync throws asynchronously
        Assert.NotNull(renderService);
        renderService!.ThrowOnNextLoad = true;

        await mainVm.LoadModelFileAsync(secondObjPath);

        Assert.True(viewportVm.HasError);
        Assert.Null(viewportVm.Scene);
        Assert.Null(viewportVm.RawUsmScene);
        Assert.Equal(string.Empty, viewportVm.LoadedFilePath);
        Assert.Equal("0 × 0 × 0", mainVm.ModelDimensions);
        Assert.DoesNotContain("Model Loaded", mainVm.LatestNotificationText, StringComparison.OrdinalIgnoreCase);

        var allNotifications = notifications.GetNotifications();
        Assert.Single(allNotifications, n => n.Title == "Model Loaded");
        Assert.Equal("Load Error", allNotifications[0].Title);
        Assert.Equal(NotificationSeverity.Error, allNotifications[0].Severity);

        var appDispatcher = System.Windows.Application.Current?.Dispatcher;
        if (appDispatcher is null || appDispatcher.CheckAccess() || !appDispatcher.Thread.IsAlive)
        {
            Assert.StartsWith("Load Error:", mainVm.LatestNotificationText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Regression_MainWindowViewModel_SceneLoadCancelled_SkipsRecentFilesAndModelLoadedNotification()
    {
        string objDir = Path.Combine(_tempRoot, "cancel_render_obj");
        Directory.CreateDirectory(objDir);
        var firstObjPath = CreateGeometry(objDir, "valid_first");
        string secondObjPath = CreateGeometry(objDir, "cancelled_second");

        // 1. Fresh VM: cancellation during LoadSceneAsync must not record recent file or publish Model Loaded
        {
            string freshAppData = Path.Combine(_tempRoot, "cancel_fresh_appdata");
            Directory.CreateDirectory(freshAppData);

            ConditionalFailingRenderService? freshRenderService = null;
            var freshServices = new ServiceCollection();
            freshServices.AddNexus3DServices(new DependencyOptions
            {
                CustomAppDataRoot = freshAppData,
                MinimumLogLevel = LogLevel.Warning
            });
            freshServices.AddSingleton<IRenderService>(sp =>
            {
                freshRenderService = new ConditionalFailingRenderService(
                    new RenderService(
                        sp.GetRequiredService<IRenderSceneAdapter>(),
                        sp.GetRequiredService<ICameraService>(),
                        sp.GetRequiredService<IBoundingBoxCalculator>()),
                    delayMs: 20)
                {
                    ThrowOperationCanceledOnNextLoad = true
                };
                return freshRenderService;
            });

            await using var freshSp = freshServices.BuildServiceProvider();
            var dbInit = freshSp.GetRequiredService<IDatabaseInitializer>();
            Assert.True((await dbInit.InitializeAsync()).IsSuccess);

            var mainVm = freshSp.GetRequiredService<MainWindowViewModel>();
            var viewportVm = freshSp.GetRequiredService<ViewportViewModel>();
            var notifications = freshSp.GetRequiredService<INotificationService>();
            var fileManager = freshSp.GetRequiredService<IFileManagerService>();

            await mainVm.LoadModelFileAsync(firstObjPath);

            Assert.False(viewportVm.HasError);
            Assert.True(viewportVm.IsLastSceneLoadCancelled);
            Assert.Null(viewportVm.Scene);
            Assert.Equal("0 × 0 × 0", mainVm.ModelDimensions);

            var recentFresh = await fileManager.GetRecentFilesAsync();
            Assert.True(recentFresh.IsSuccess, recentFresh.ErrorMessage);
            Assert.DoesNotContain(recentFresh.Value!, f =>
                string.Equals(Path.GetFullPath(f.FilePath), Path.GetFullPath(firstObjPath), StringComparison.OrdinalIgnoreCase));

            Assert.DoesNotContain(notifications.GetNotifications(), n => n.Title == "Model Loaded");
        }

        // 2. Prior valid load (3.0 × 2.0 × 1.0), then cancelled second load: preserves prior scene & dimensions
        {
            string priorAppData = Path.Combine(_tempRoot, "cancel_prior_appdata");
            Directory.CreateDirectory(priorAppData);

            ConditionalFailingRenderService? priorRenderService = null;
            var priorServices = new ServiceCollection();
            priorServices.AddNexus3DServices(new DependencyOptions
            {
                CustomAppDataRoot = priorAppData,
                MinimumLogLevel = LogLevel.Warning
            });
            priorServices.AddSingleton<IRenderService>(sp =>
            {
                priorRenderService = new ConditionalFailingRenderService(
                    new RenderService(
                        sp.GetRequiredService<IRenderSceneAdapter>(),
                        sp.GetRequiredService<ICameraService>(),
                        sp.GetRequiredService<IBoundingBoxCalculator>()),
                    delayMs: 20);
                return priorRenderService;
            });

            await using var priorSp = priorServices.BuildServiceProvider();
            var dbInit = priorSp.GetRequiredService<IDatabaseInitializer>();
            Assert.True((await dbInit.InitializeAsync()).IsSuccess);

            var mainVm = priorSp.GetRequiredService<MainWindowViewModel>();
            var viewportVm = priorSp.GetRequiredService<ViewportViewModel>();
            var notifications = priorSp.GetRequiredService<INotificationService>();
            var fileManager = priorSp.GetRequiredService<IFileManagerService>();

            await mainVm.LoadModelFileAsync(firstObjPath);

            Assert.False(viewportVm.HasError);
            Assert.False(viewportVm.IsLastSceneLoadCancelled);
            Assert.NotNull(viewportVm.Scene);
            Assert.Equal("3.0 × 2.0 × 1.0", mainVm.ModelDimensions);
            Assert.Single(notifications.GetNotifications(), n => n.Title == "Model Loaded");

            var priorScene = viewportVm.Scene;
            Assert.NotNull(priorRenderService);
            priorRenderService!.ThrowOperationCanceledOnNextLoad = true;

            await mainVm.LoadModelFileAsync(secondObjPath);

            Assert.False(viewportVm.HasError);
            Assert.True(viewportVm.IsLastSceneLoadCancelled);
            Assert.NotNull(viewportVm.Scene);
            Assert.Same(priorScene, viewportVm.Scene);
            Assert.Equal("3.0 × 2.0 × 1.0", mainVm.ModelDimensions);

            var recentAfterCancel = await fileManager.GetRecentFilesAsync();
            Assert.True(recentAfterCancel.IsSuccess, recentAfterCancel.ErrorMessage);
            Assert.Contains(recentAfterCancel.Value!, f =>
                string.Equals(Path.GetFullPath(f.FilePath), Path.GetFullPath(firstObjPath), StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(recentAfterCancel.Value!, f =>
                string.Equals(Path.GetFullPath(f.FilePath), Path.GetFullPath(secondObjPath), StringComparison.OrdinalIgnoreCase));

            var loadedNotifs = notifications.GetNotifications().Where(n => n.Title == "Model Loaded").ToList();
            Assert.Single(loadedNotifs);
            Assert.Contains(Path.GetFileName(firstObjPath), loadedNotifs[0].Message, StringComparison.Ordinal);
        }
    }

    private sealed class FakePluginDescriptor : IFormatDescriptor
    {
        public FakePluginDescriptor(string shortCode, string ext, bool supportsExport = false)
        {
            ShortCode = shortCode;
            PrimaryExtension = ext;
            SupportedExtensions = [ext];
            SupportsExport = supportsExport;
        }

        public ModelFormatType FormatType => ModelFormatType.Custom;
        public string DisplayName => $"Fake {ShortCode}";
        public string ShortCode { get; }
        public string PrimaryExtension { get; }
        public IReadOnlyList<string> SupportedExtensions { get; }
        public GeometryKind NativeGeometryKind => GeometryKind.PolygonMesh;
        public bool SupportsImport => true;
        public bool SupportsExport { get; }
        public string Description => "Test plugin descriptor";
        public bool CanHandleExtension(string filePathOrExtension) =>
            filePathOrExtension.EndsWith(PrimaryExtension, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakePluginParser : IFormatParser, IModelFormatParser
    {
        public FakePluginParser(string formatIdentifier) => FormatIdentifier = formatIdentifier;
        public string FormatIdentifier { get; }
        public ModelFormatType SupportedFormat => ModelFormatType.Custom;
        public Task<OperationResult<ModelDocumentSummary>> InspectAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<ModelDocumentSummary>.Failure("NOT_IMPL", "Not used"));
        public Task<Result<Scene3D>> ParseToSceneAsync(Stream stream, ParseOptions? options = null, CancellationToken cancellationToken = default)
        {
            var scene = new Scene3D { Name = $"ParsedBy:{FormatIdentifier}" };
            var mesh = new MeshData("TestTri");
            mesh.Vertices.Add(new Vertex(new Vector3D(0, 0, 0)));
            mesh.Vertices.Add(new Vertex(new Vector3D(1, 0, 0)));
            mesh.Vertices.Add(new Vertex(new Vector3D(0, 1, 0)));
            mesh.Faces.Add(new Face([0, 1, 2]));
            var obj = new SceneObject("TestObj");
            obj.Meshes.Add(mesh);
            scene.Graph.AddNode(scene.Graph.Root, new SceneNode("TestNode", obj));
            return Task.FromResult(Result<Scene3D>.Success(scene));
        }
    }

    private sealed class FakePluginExporter : IFormatExporter, IModelFormatExporter
    {
        public FakePluginExporter(string formatIdentifier) => FormatIdentifier = formatIdentifier;
        public string FormatIdentifier { get; }
        public ModelFormatType TargetFormat => ModelFormatType.Custom;
        public Task<OperationResult> ValidateTargetAsync(string outputFilePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public async Task<FormatExportReport> ExportSceneAsync(Scene3D scene, Stream destination, ExportOptions? options = null, CancellationToken cancellationToken = default)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"ExportedBy:{FormatIdentifier}");
            await destination.WriteAsync(payload, cancellationToken);
            return new FormatExportReport(true, payload.Length, new LossReport(), []);
        }
    }

    private sealed class FakeRawOnlyParser : IFormatParser
    {
        public FakeRawOnlyParser(string formatIdentifier) => FormatIdentifier = formatIdentifier;
        public string FormatIdentifier { get; }
        public Task<Result<Scene3D>> ParseToSceneAsync(Stream stream, ParseOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Scene3D>.Success(new Scene3D { Name = $"ParsedBy:{FormatIdentifier}" }));
    }

    private sealed class FakeRawOnlyExporter : IFormatExporter
    {
        public FakeRawOnlyExporter(string formatIdentifier) => FormatIdentifier = formatIdentifier;
        public string FormatIdentifier { get; }
        public async Task<FormatExportReport> ExportSceneAsync(Scene3D scene, Stream destination, ExportOptions? options = null, CancellationToken cancellationToken = default)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"ExportedBy:{FormatIdentifier}");
            await destination.WriteAsync(payload, cancellationToken);
            return new FormatExportReport(true, payload.Length, new LossReport(), []);
        }
    }

    private sealed class FakeDynamicFormatProvider : IDynamicFormatProvider
    {
        private readonly IReadOnlyList<IFormatParser> _parsers;
        private readonly IReadOnlyList<IFormatExporter> _exporters;
        public FakeDynamicFormatProvider(IReadOnlyList<IFormatParser> parsers, IReadOnlyList<IFormatExporter>? exporters = null)
        {
            _parsers = parsers;
            _exporters = exporters ?? [];
        }
        public IReadOnlyList<IFormatParser> GetParsers() => _parsers;
        public IReadOnlyList<IFormatExporter> GetExporters() => _exporters;
    }

    private sealed class AsyncYieldingRenderService : IRenderService
    {
        private readonly IRenderService _inner;
        private readonly int _delayMs;

        public AsyncYieldingRenderService(IRenderService inner, int delayMs)
        {
            _inner = inner;
            _delayMs = delayMs;
        }

        public RenderScene? CurrentScene => _inner.CurrentScene;
        public RenderSettings Settings { get => _inner.Settings; set => _inner.Settings = value; }
        public CameraState Camera { get => _inner.Camera; set => _inner.Camera = value; }
        public SelectionInfo CurrentSelection => _inner.CurrentSelection;

        public async Task<RenderScene> LoadSceneAsync(Scene3D scene, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delayMs, cancellationToken);
            return await _inner.LoadSceneAsync(scene, cancellationToken);
        }

        public void UpdateSettings(RenderSettings settings) => _inner.UpdateSettings(settings);
        public void SelectNode(string? nodeId) => _inner.SelectNode(nodeId);
        public void SelectBone(string? boneName) => _inner.SelectBone(boneName);
        public void ClearSelection() => _inner.ClearSelection();
    }

    private sealed class ConditionalFailingRenderService : IRenderService
    {
        private readonly IRenderService _inner;
        private readonly int _delayMs;

        public bool ThrowOnNextLoad { get; set; }
        public bool ThrowOperationCanceledOnNextLoad { get; set; }

        public ConditionalFailingRenderService(IRenderService inner, int delayMs)
        {
            _inner = inner;
            _delayMs = delayMs;
        }

        public RenderScene? CurrentScene => _inner.CurrentScene;
        public RenderSettings Settings { get => _inner.Settings; set => _inner.Settings = value; }
        public CameraState Camera { get => _inner.Camera; set => _inner.Camera = value; }
        public SelectionInfo CurrentSelection => _inner.CurrentSelection;

        public async Task<RenderScene> LoadSceneAsync(Scene3D scene, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delayMs, cancellationToken);
            if (ThrowOperationCanceledOnNextLoad)
            {
                throw new OperationCanceledException("Simulated scene load cancellation.");
            }
            if (ThrowOnNextLoad)
            {
                throw new InvalidOperationException("Simulated GPU render failure.");
            }
            return await _inner.LoadSceneAsync(scene, cancellationToken);
        }

        public void UpdateSettings(RenderSettings settings) => _inner.UpdateSettings(settings);
        public void SelectNode(string? nodeId) => _inner.SelectNode(nodeId);
        public void SelectBone(string? boneName) => _inner.SelectBone(boneName);
        public void ClearSelection() => _inner.ClearSelection();
    }

    private sealed class NonSeekableReadStream : Stream
    {
        private readonly Stream _inner;
        public bool WasDisposed { get; private set; }

        public NonSeekableReadStream(Stream inner) => _inner = inner;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Application.Models;
using NEXUS3D.Application.UseCases;
using NEXUS3D.Conversion.Abstractions.Interfaces;
using NEXUS3D.Conversion.Abstractions.Models;
using NEXUS3D.Conversion.Engine;
using NEXUS3D.Conversion.Engine.DependencyInjection;
using NEXUS3D.Conversion.Engine.Services;
using NEXUS3D.Domain.Common;
using NEXUS3D.Domain.Entities;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Repositories;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Formats.BedrockGeometry;
using NEXUS3D.Formats.BedrockGeometry.Services;
using NEXUS3D.Formats.Schematic;
using NEXUS3D.Formats.Schematic.Services;
using NEXUS3D.Formats.VoxelJson;
using NEXUS3D.Formats.VoxelJson.Services;
using NEXUS3D.Infrastructure.Configuration;
using NEXUS3D.Infrastructure.Formats;
using NEXUS3D.Infrastructure.Persistence;
using NEXUS3D.Infrastructure.Persistence.Repositories;
using NEXUS3D.PluginSystem.Services;
using NEXUS3D.Shared.Results;
using Xunit;

namespace NEXUS3D.Plugin.Integration.Tests;

public sealed class M5FormatRegistryAndPluginTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly ServiceProvider _serviceProvider;

    public M5FormatRegistryAndPluginTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Nexus3D_M5PluginReg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);

        string dbPath = Path.Combine(_tempDirectory, "nexus3d_m5_test.db");
        string pluginsDir = Path.Combine(_tempDirectory, "plugins");
        Directory.CreateDirectory(pluginsDir);

        string samplePluginSourceDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../plugins/NEXUS3D.Sample.Plugin"));
        string sampleTargetDir = Path.Combine(pluginsDir, "NEXUS3D.Sample.Plugin");
        Directory.CreateDirectory(sampleTargetDir);

        string manifestSource = Path.Combine(samplePluginSourceDir, "manifest.json");
        if (File.Exists(manifestSource))
        {
            File.Copy(manifestSource, Path.Combine(sampleTargetDir, "manifest.json"), true);
        }

        string binDebugDir = Path.Combine(samplePluginSourceDir, "bin", "Debug", "net10.0");
        string binReleaseDir = Path.Combine(samplePluginSourceDir, "bin", "Release", "net10.0");
        string binDir = Directory.Exists(binDebugDir) ? binDebugDir : binReleaseDir;
        if (Directory.Exists(binDir))
        {
            foreach (var file in Directory.GetFiles(binDir, "*.dll"))
            {
                File.Copy(file, Path.Combine(sampleTargetDir, Path.GetFileName(file)), true);
            }
        }

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddDebug());
        services.AddSingleton(new DatabaseConfiguration(dbPath));
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<DatabaseSchemaMigrator>();
        services.AddSingleton<IPluginRegistrationRepository, SqlitePluginRegistrationRepository>();
        services.AddSingleton<IFormatRegistry>(_ => new FormatRegistry());

        services.AddSchematicFormatServices();
        services.AddVoxelJsonFormatServices();
        services.AddBedrockGeometryFormatServices();
        services.AddNexusConversionEngine();

        services.AddSingleton<PluginManager>(sp =>
        {
            var repo = sp.GetRequiredService<IPluginRegistrationRepository>();
            var reg = sp.GetRequiredService<IFormatRegistry>();
            var logger = sp.GetRequiredService<ILogger<PluginManager>>();
            return new PluginManager(repo, reg, sp, logger, pluginsDir, Path.Combine(_tempDirectory, "data"));
        });
        services.AddSingleton<IPluginManager>(sp => sp.GetRequiredService<PluginManager>());
        services.AddSingleton<IDynamicFormatProvider>(sp => sp.GetRequiredService<PluginManager>());

        _serviceProvider = services.BuildServiceProvider();

        var factory = _serviceProvider.GetRequiredService<SqliteConnectionFactory>();
        var migrator = _serviceProvider.GetRequiredService<DatabaseSchemaMigrator>();
        using var connection = factory.CreateOpenConnectionAsync().GetAwaiter().GetResult();
        migrator.MigrateAsync(connection).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, true);
            }
        }
        catch { }
    }

    [Fact]
    public void FormatRegistry_CustomPluginSharingShortCode_CoexistsWithBuiltInAndUnregistersSafely()
    {
        var registry = new FormatRegistry();
        int initialCount = registry.GetAllFormats().Count;

        // Re-registering built-in NEXUS3D.Formats.Schematic.SchematicFormatDescriptor must remain deduplicated
        registry.RegisterDescriptor(new NEXUS3D.Formats.Schematic.SchematicFormatDescriptor());
        Assert.Equal(initialCount, registry.GetAllFormats().Count);

        // Registering a Custom plugin sharing ShortCode "SCHEM" with distinct PrimaryExtension ".pschem" must succeed
        var customSchemDescriptor = new CustomSharedShortCodeDescriptor("SCHEM", ".pschem");
        registry.RegisterDescriptor(customSchemDescriptor);
        Assert.Equal(initialCount + 1, registry.GetAllFormats().Count);

        // Registering a second Custom plugin with the same ".pschem" extension must deduplicate
        registry.RegisterDescriptor(new CustomSharedShortCodeDescriptor("SCHEM", ".pschem"));
        Assert.Equal(initialCount + 1, registry.GetAllFormats().Count);

        // Extension resolution must distinguish .pschem and .obj
        Assert.Same(customSchemDescriptor, registry.ResolveByFilePath("custom_mesh.pschem"));
        var builtInSchem = registry.ResolveByFilePath("standard_mesh.schem");
        Assert.NotNull(builtInSchem);
        Assert.Equal(ModelFormatType.Schematic, builtInSchem.FormatType);

        // Unregistering by ShortCode "SCHEM" must remove the Custom plugin descriptor, NEVER the built-in NEXUS3D.Formats.Schematic.SchematicFormatDescriptor
        Assert.True(registry.UnregisterDescriptor("SCHEM"));
        Assert.Null(registry.ResolveByFilePath("custom_mesh.pschem"));

        var remainingSchem = registry.ResolveByFilePath("standard_mesh.schem");
        Assert.NotNull(remainingSchem);
        Assert.Equal(ModelFormatType.Schematic, remainingSchem.FormatType);
        Assert.Equal(initialCount, registry.GetAllFormats().Count);
    }

    [Fact]
    public void FormatRegistry_OrderIndependentRegistration_CustomBeforeBuiltIn_PreservesBothAndUnregistersSafely()
    {
        var customSchemDescriptor = new CustomSharedShortCodeDescriptor("SCHEM", ".pschem");
        var registry = new FormatRegistry([customSchemDescriptor]);

        // Register built-in formats AFTER custom descriptor sharing ShortCode "SCHEM"
        var builtInSchem = new NEXUS3D.Formats.Schematic.SchematicFormatDescriptor();
        registry.RegisterDescriptor(builtInSchem);
        registry.RegisterDescriptor(new SchematicFormatDescriptor());
        registry.RegisterDescriptor(new VoxelJsonFormatDescriptor());
        registry.RegisterDescriptor(new BedrockGeometryFormatDescriptor());

        // Re-registering built-in NEXUS3D.Formats.Schematic.SchematicFormatDescriptor must deduplicate against builtInSchem
        int countAfterBuiltIns = registry.GetAllFormats().Count;
        registry.RegisterDescriptor(new NEXUS3D.Formats.Schematic.SchematicFormatDescriptor());
        Assert.Equal(countAfterBuiltIns, registry.GetAllFormats().Count);

        // Both custom .pschem and built-in .obj must resolve properly
        Assert.Same(customSchemDescriptor, registry.ResolveByFilePath("custom_first.pschem"));
        var resolvedBuiltIn = registry.ResolveByFilePath("standard.schem");
        Assert.NotNull(resolvedBuiltIn);
        Assert.Equal(ModelFormatType.Schematic, resolvedBuiltIn.FormatType);

        // Unregistering by ShortCode "SCHEM" must remove Custom descriptor first and keep built-in Obj
        Assert.True(registry.UnregisterDescriptor("SCHEM"));
        Assert.Null(registry.ResolveByFilePath("custom_first.pschem"));
        Assert.NotNull(registry.ResolveByFilePath("standard.schem"));
    }

    [Fact]
    public async Task CustomPluginSharingObjShortCode_LoadsConvertsAndDisableKeepsBuiltInObjWorking()
    {
        var registry = new FormatRegistry();
        var customDescriptor = new CustomSharedShortCodeDescriptor("SCHEM", ".pschem", supportsExport: true);
        registry.RegisterDescriptor(customDescriptor);

        var customParser = new CustomPobjParser("custom:pschem");
        var customExporter = new CustomPobjExporter("custom:pschem");
        var dynamicProvider = new StubDynamicFormatProvider([customParser], [customExporter]);

        var builtInParsers = _serviceProvider.GetServices<IFormatParser>().ToList();
        var builtInExporters = _serviceProvider.GetServices<IFormatExporter>().ToList();

        var loader = new ModelLoadingService(
            registry,
            builtInParsers,
            NullLogger<ModelLoadingService>.Instance,
            dynamicProvider);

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

        string pschemPath = Path.Combine(_tempDirectory, "plugin_mesh.pschem");
        await File.WriteAllTextAsync(pschemPath, "POBJ_MESH");

        // 1. Load .pschem via ModelLoadingService
        var loadPobj = await loader.LoadModelAsync(pschemPath);
        Assert.True(loadPobj.IsSuccess, loadPobj.ErrorMessage);
        Assert.Equal("ParsedBy:custom:pschem", loadPobj.Value!.Name);

        // 2. Convert .pschem -> .obj via UniversalConversionPipeline
        string objOutPath = Path.Combine(_tempDirectory, "converted_from_pschem.schem");
        var convertRes = await pipeline.ExecuteAsync(new ConversionRequest(
            SourceFilePath: pschemPath,
            TargetFilePath: objOutPath,
            SourceFormat: ModelFormatType.Custom,
            TargetFormat: ModelFormatType.Schematic));
        Assert.True(convertRes.IsSuccess, convertRes.ErrorMessage);
        Assert.True(File.Exists(objOutPath));

        // 3. Unregister by ShortCode "SCHEM" (simulating PluginManager disable) and verify built-in .obj still loads
        Assert.True(registry.UnregisterDescriptor("SCHEM"));
        Assert.Null(registry.ResolveByFilePath(pschemPath));
        Assert.NotNull(registry.ResolveByFilePath(objOutPath));

        var loadBuiltInObj = await loader.LoadModelAsync(objOutPath);
        Assert.True(loadBuiltInObj.IsSuccess, loadBuiltInObj.ErrorMessage);
        Assert.NotEmpty(loadBuiltInObj.Value!.Graph.Root.Children);
    }

    [Fact]
    public async Task PluginManager_DisableSamplePlugin_UnregistersByExtensionAndPreservesBuiltInFormats()
    {
        var pluginManager = _serviceProvider.GetRequiredService<IPluginManager>();
        var registry = _serviceProvider.GetRequiredService<IFormatRegistry>();

        await pluginManager.DiscoverAndLoadPluginsAsync();
        Assert.NotNull(registry.ResolveByFilePath("sample.rawvox"));

        var loaded = pluginManager.GetAllPlugins();
        var samplePlugin = Assert.Single(loaded, p => p.RegisteredDescriptors.Any(d => d.PrimaryExtension.Equals(".rawvox", StringComparison.OrdinalIgnoreCase)));

        var disableResult = await pluginManager.DisablePluginAsync(samplePlugin.Manifest.Id);
        Assert.True(disableResult.IsSuccess, disableResult.ErrorMessage);

        Assert.Null(registry.ResolveByFilePath("sample.rawvox"));
        Assert.NotNull(registry.ResolveByFilePath("standard.schem"));
        Assert.NotNull(registry.ResolveByFilePath("castle.schem"));
        Assert.NotNull(registry.ResolveByFilePath("entity.geo.json"));
    }

    private sealed class CustomSharedShortCodeDescriptor : IFormatDescriptor
    {
        public CustomSharedShortCodeDescriptor(string shortCode, string primaryExtension, bool supportsExport = false)
        {
            ShortCode = shortCode;
            PrimaryExtension = primaryExtension;
            SupportedExtensions = [primaryExtension];
            SupportsExport = supportsExport;
        }

        public ModelFormatType FormatType => ModelFormatType.Custom;
        public string DisplayName => $"Custom {ShortCode} ({PrimaryExtension})";
        public string ShortCode { get; }
        public string PrimaryExtension { get; }
        public IReadOnlyList<string> SupportedExtensions { get; }
        public GeometryKind NativeGeometryKind => GeometryKind.PolygonMesh;
        public bool SupportsImport => true;
        public bool SupportsExport { get; }
        public string Description => "Custom test descriptor sharing ShortCode";
        public bool CanHandleExtension(string filePathOrExtension) =>
            filePathOrExtension.EndsWith(PrimaryExtension, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CustomPobjParser : IFormatParser, IModelFormatParser
    {
        public CustomPobjParser(string formatIdentifier) => FormatIdentifier = formatIdentifier;
        public string FormatIdentifier { get; }
        public ModelFormatType SupportedFormat => ModelFormatType.Custom;
        public Task<OperationResult<ModelDocumentSummary>> InspectAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<ModelDocumentSummary>.Failure("NOT_USED", "Not used"));

        public Task<Result<Scene3D>> ParseToSceneAsync(Stream stream, ParseOptions? options = null, CancellationToken cancellationToken = default)
        {
            var scene = new Scene3D { Name = $"ParsedBy:{FormatIdentifier}" };
            var mesh = new MeshData("PobjTri")
            {
                Vertices =
                [
                    new Vertex(new Vector3D(0, 0, 0)),
                    new Vertex(new Vector3D(1, 0, 0)),
                    new Vertex(new Vector3D(0, 1, 0))
                ],
                Faces = [new Face([0, 1, 2])]
            };
            var obj = new SceneObject("PobjObj");
            obj.Meshes.Add(mesh);
            scene.Graph.AddNode(scene.Graph.Root, new SceneNode("PobjNode", obj));
            return Task.FromResult(Result<Scene3D>.Success(scene));
        }
    }

    private sealed class CustomPobjExporter : IFormatExporter, IModelFormatExporter
    {
        public CustomPobjExporter(string formatIdentifier) => FormatIdentifier = formatIdentifier;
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

    private sealed class StubDynamicFormatProvider : IDynamicFormatProvider
    {
        private readonly IReadOnlyList<IFormatParser> _parsers;
        private readonly IReadOnlyList<IFormatExporter> _exporters;

        public StubDynamicFormatProvider(IReadOnlyList<IFormatParser> parsers, IReadOnlyList<IFormatExporter> exporters)
        {
            _parsers = parsers;
            _exporters = exporters;
        }

        public IReadOnlyList<IFormatParser> GetParsers() => _parsers;
        public IReadOnlyList<IFormatExporter> GetExporters() => _exporters;
    }
}

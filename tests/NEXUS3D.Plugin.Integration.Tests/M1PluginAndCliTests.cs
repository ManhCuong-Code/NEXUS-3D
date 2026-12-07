using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Application.UseCases;
using NEXUS3D.Conversion.Engine.DependencyInjection;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Repositories;
using NEXUS3D.Formats.Abstractions;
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
using Nexus3D.CLI.Arguments;
using Nexus3D.CLI.Commands;
using Xunit;

namespace NEXUS3D.Plugin.Integration.Tests;

public sealed class M1PluginAndCliTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly ServiceProvider _serviceProvider;
    private readonly IPluginManager _pluginManager;

    public M1PluginAndCliTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Nexus3D_M1PluginCli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);

        string dbPath = Path.Combine(_tempDirectory, "nexus3d_test.db");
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

        string binReleaseDir = Path.Combine(samplePluginSourceDir, "bin", "Release", "net10.0");
        string binDebugDir = Path.Combine(samplePluginSourceDir, "bin", "Debug", "net10.0");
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
        services.AddSingleton<IFormatRegistry>(new FormatRegistry(
        [
            new SchematicFormatDescriptor(),
            new VoxelJsonFormatDescriptor(),
            new NEXUS3D.Formats.BedrockGeometry.BedrockGeometryFormatDescriptor()
        ]));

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
        services.AddSingleton<IModelLoadingService, ModelLoadingService>();
        services.AddSingleton<ConvertCommandHandler>();

        _serviceProvider = services.BuildServiceProvider();

        var factory = _serviceProvider.GetRequiredService<SqliteConnectionFactory>();
        var migrator = _serviceProvider.GetRequiredService<DatabaseSchemaMigrator>();
        using var connection = factory.CreateOpenConnectionAsync().GetAwaiter().GetResult();
        migrator.MigrateAsync(connection).GetAwaiter().GetResult();

        _pluginManager = _serviceProvider.GetRequiredService<IPluginManager>();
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

    [Theory]
    [InlineData("plugin_model.rawvox")]
    [InlineData("plugin_model.rvox")]
    public async Task ModelLoadingService_LoadsPluginFormatViaIDynamicFormatProvider(string fileName)
    {
        await _pluginManager.DiscoverAndLoadPluginsAsync();

        string rawvoxContent = """
        RAWVOX1
        NAME PluginModel
        DIMENSIONS 2 2 2
        PALETTE 1
        0 minecraft:stone
        VOXELS 2
        0 0 0 0
        1 1 1 0
        VERTICES 3
        0.0 0.0 0.0
        1.0 0.0 0.0
        0.0 1.0 0.0
        FACES 1
        0 1 2
        """;

        string filePath = Path.Combine(_tempDirectory, fileName);
        await File.WriteAllTextAsync(filePath, rawvoxContent);

        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var descriptor = loader.DetectFormat(filePath);

        Assert.NotNull(descriptor);
        Assert.Equal("RAWVOX", descriptor.ShortCode);

        var loadResult = await loader.LoadModelAsync(filePath);
        Assert.True(loadResult.IsSuccess, loadResult.ErrorMessage);
        Assert.NotNull(loadResult.Value);
        Assert.NotEmpty(loadResult.Value.Graph.Root.Children);
    }

    [Fact]
    public async Task ConvertCommandHandler_PlainJsonBedrockWithLargePrefix_ConvertsToSchematicSuccessfully()
    {
        string padding = new string('p', 5200);
        string bedrockJson = $$"""
        {
          "format_version": "1.16.0",
          "__comment": "{{padding}}",
          "minecraft:geometry": [
            {
              "description": {
                "identifier": "geometry.cli_bedrock",
                "texture_width": 16,
                "texture_height": 16
              },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "origin": [0, 0, 0], "size": [4, 4, 4], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;

        string inputPath = Path.Combine(_tempDirectory, "cli_bedrock_entity.json");
        string outputPath = Path.Combine(_tempDirectory, "cli_bedrock_entity.schem");
        await File.WriteAllTextAsync(inputPath, bedrockJson);

        var handler = _serviceProvider.GetRequiredService<ConvertCommandHandler>();
        int exitCode = await handler.ExecuteAsync(new ParsedArguments
        {
            Command = CliCommandType.Convert,
            InputPath = inputPath,
            OutputPath = outputPath,
            Overwrite = true
        }, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(outputPath));
        Assert.Equal(0x1f, (await File.ReadAllBytesAsync(outputPath))[0]);
    }
}

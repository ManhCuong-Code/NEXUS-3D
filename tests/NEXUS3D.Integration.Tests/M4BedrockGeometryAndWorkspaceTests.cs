using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NEXUS3D.App.Bootstrap;
using NEXUS3D.App.ViewModels;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Services;

namespace NEXUS3D.Integration.Tests;

public sealed class M4BedrockGeometryAndWorkspaceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServiceProvider _serviceProvider;

    public M4BedrockGeometryAndWorkspaceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NEXUS3D_M4_Tests_{Guid.NewGuid():N}");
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

    private static byte[] CreateMinimalPng() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    [Fact]
    public async Task ModelLoadingService_MixedInvalidAndValidCubesWithChildBoneAndPolyMesh_AlignsWorkspaceNodesAndEdits()
    {
        string geoPath = Path.Combine(_tempRoot, "mixed_hierarchy.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.mixed_hierarchy", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "torso",
                  "pivot": [0, 12, 0],
                  "cubes": [
                    { "origin": [0, 0, 0], "size": [4, 4, 4], "pivot": ["bad", 0, 0], "uv": [0, 0] },
                    { "origin": [-4, 12, -2], "size": [8, 12, 4], "uv": [16, 16] },
                    { "origin": [-3, 2, -2], "size": [6, 10, 4], "uv": [0, 16] }
                  ],
                  "poly_mesh": {
                    "positions": [ [0, 12, 0], [2, 14, 0], [2, 12, 0] ],
                    "normals": [ [0, 0, 1] ],
                    "uvs": [ [0, 0], [0.5, 0], [0.5, 0.5] ],
                    "polys": [ [ [0, 0, 0], [1, 0, 1], [2, 0, 2] ] ]
                  }
                },
                {
                  "name": "head",
                  "parent": "torso",
                  "pivot": [0, 24, 0],
                  "cubes": [
                    { "origin": [-4, 24, -4], "size": [8, 8, 8], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var loadResult = await loader.LoadModelAsync(geoPath);

        Assert.True(loadResult.IsSuccess, loadResult.ErrorMessage);
        Scene3D scene = loadResult.Value!;

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(scene, geoPath);

        // Source cubes: 3 (torso) + 1 (head) = 4; valid = 3; invalid = 1; generated meshes = 3 cubes + 1 poly_mesh = 4
        Assert.Equal(4, vm.TotalCubes);
        Assert.Equal(4, vm.SourceCubeCount);
        Assert.Equal(3, vm.ValidCubes);
        Assert.Equal(3, vm.ValidCubeCount);
        Assert.Equal(1, vm.ErrorCubes);
        Assert.Equal(1, vm.InvalidCubeCount);
        Assert.Equal(4, vm.Meshes);
        Assert.Equal(4, vm.GeneratedMeshCount);

        Assert.True(vm.HasInvalidCubeWarning);
        Assert.False(string.IsNullOrWhiteSpace(vm.InvalidCubeWarningMessage));
        Assert.NotEmpty(vm.InvalidCubeWarnings);

        var torsoVm = vm.Geometries[0].Bones.Single(b => b.Name == "torso");
        Assert.Equal(2, torsoVm.Cubes.Count);
        Assert.Single(torsoVm.Children);
        Assert.Equal("head", torsoVm.Children[0].Name);

        // Valid cubes on torso must map to original source cubeIndex 1 and 2 (never 0 and never head child bone)
        SceneNode cubeNode1 = scene.Graph.FindNode(torsoVm.Cubes[0].NodeId!.Value)!;
        SceneNode cubeNode2 = scene.Graph.FindNode(torsoVm.Cubes[1].NodeId!.Value)!;
        Assert.Equal("torso_cube_1", cubeNode1.Name);
        Assert.Equal("torso_cube_2", cubeNode2.Name);
        Assert.Equal(1, cubeNode1.Object!.Properties["bedrock.cubeIndex"].GetInt32());
        Assert.Equal(2, cubeNode2.Object!.Properties["bedrock.cubeIndex"].GetInt32());

        // Editing valid cube 1 must mutate ONLY cubeNode1's mesh (cubeNode2 unchanged)
        Vector3D cube2OriginalV0 = cubeNode2.Object.Meshes[0].Vertices[0].Position;
        Vector3D cube1OriginalV0 = cubeNode1.Object.Meshes[0].Vertices[0].Position;
        torsoVm.Cubes[0].Origin = "10.0, 20.0, 30.0";

        Assert.NotEqual(cube1OriginalV0, cubeNode1.Object.Meshes[0].Vertices[0].Position);
        Assert.Equal(cube2OriginalV0, cubeNode2.Object.Meshes[0].Vertices[0].Position);
    }

    [Fact]
    public async Task LoadFromScene_AllCubesInvalid_PreservesZeroValidCubesAndZeroMeshesWithWarning()
    {
        string geoPath = Path.Combine(_tempRoot, "all_invalid.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.all_invalid", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "size": [2, 2, 2], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [-2, 2, 2], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
        var loadResult = await loader.LoadModelAsync(geoPath);
        Assert.True(loadResult.IsSuccess, loadResult.ErrorMessage);

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(loadResult.Value!, geoPath);

        Assert.Equal(2, vm.TotalCubes);
        Assert.Equal(0, vm.ValidCubes);
        Assert.Equal(2, vm.ErrorCubes);
        Assert.Equal(0, vm.Meshes);
        Assert.True(vm.HasInvalidCubeWarning);
        Assert.Contains("2 invalid", vm.InvalidCubeWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(vm.Geometries[0].Bones[0].Cubes);
    }

    [Fact]
    public async Task LoadFromScene_DuplicateAndEmptyBoneNames_PreservesAllBonesAndCubesWithoutOverwrite()
    {
        string geoPath = Path.Combine(_tempRoot, "dup_empty_bones.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.dup_empty", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "arm", "pivot": [1, 0, 0], "cubes": [ { "origin": [0, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ] },
                { "name": "arm", "pivot": [2, 0, 0], "cubes": [ { "origin": [2, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ] },
                { "pivot": [3, 0, 0], "cubes": [ { "origin": [3, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ] }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(readResult.Scene!, geoPath);

        Assert.Equal(3, vm.TotalBones);
        Assert.Equal(3, vm.Geometries[0].Bones.Count);
        Assert.All(vm.Geometries[0].Bones, b =>
        {
            Assert.NotNull(b.NodeId);
            Assert.Single(b.Cubes);
            Assert.NotNull(b.Cubes[0].NodeId);
        });
        Assert.Equal(3, vm.Geometries[0].Bones.Select(b => b.NodeId!.Value).Distinct().Count());
    }

    [Fact]
    public async Task CheckHasSkinTexture_ResolvesWithExplicitPathAndNullPathFallback()
    {
        string skinDir = Path.Combine(_tempRoot, "skin_discovery");
        Directory.CreateDirectory(skinDir);
        string geoPath = Path.Combine(skinDir, "custom.entity.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.humanoid.guardian", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "root", "pivot": [0, 0, 0], "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ] }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var withoutSkinRead = await parser.ReadFileAsync(geoPath);
        Assert.True(withoutSkinRead.IsSuccess);
        Assert.Equal(Path.GetFullPath(geoPath), withoutSkinRead.Scene!.Metadata.Source?.OriginalFileName);

        var vmNoSkin = new BedrockWorkspaceViewModel();
        vmNoSkin.LoadFromScene(withoutSkinRead.Scene);
        Assert.True(vmNoSkin.HasMissingTextureWarning);
        Assert.Equal(0, vmNoSkin.TexturesFound);
        Assert.Equal(1, vmNoSkin.MissingTextures);

        // Place companion skin matching dot-segment "guardian.png" under textures/entity
        string entityTexDir = Path.Combine(skinDir, "textures", "entity");
        Directory.CreateDirectory(entityTexDir);
        await File.WriteAllBytesAsync(Path.Combine(entityTexDir, "guardian.png"), CreateMinimalPng());

        // Null explicit filePath fallback via OriginalFileName
        var vmNullFallback = new BedrockWorkspaceViewModel();
        vmNullFallback.LoadFromScene(withoutSkinRead.Scene, null);
        Assert.False(vmNullFallback.HasMissingTextureWarning);
        Assert.Equal(1, vmNullFallback.TexturesFound);
        Assert.Equal(0, vmNullFallback.MissingTextures);

        // Explicit filePath
        var vmExplicit = new BedrockWorkspaceViewModel();
        vmExplicit.LoadFromScene(withoutSkinRead.Scene, geoPath);
        Assert.False(vmExplicit.HasMissingTextureWarning);
        Assert.Equal(1, vmExplicit.TexturesFound);
        Assert.Equal(0, vmExplicit.MissingTextures);
    }

    [Fact]
    public void ViewportViewModel_StaDispatcher_LoadsMixedBedrockModelAndSelectsExactCubeNode()
    {
        RunOnStaThreadAsync(async () =>
        {
            string staDir = Path.Combine(_tempRoot, "sta_bedrock");
            Directory.CreateDirectory(staDir);
            string geoPath = Path.Combine(staDir, "sta_model.geo.json");
            string skinPath = Path.Combine(staDir, "sta_guardian.png");
            await File.WriteAllBytesAsync(skinPath, CreateMinimalPng());

            const string json = """
            {
              "format_version": "1.16.0",
              "minecraft:geometry": [
                {
                  "description": { "identifier": "geometry.sta_guardian", "texture_width": 64, "texture_height": 64 },
                  "bones": [
                    {
                      "name": "root",
                      "pivot": [0, 0, 0],
                      "cubes": [
                        { "origin": [0, 0, 0], "size": [-1, 2, 2], "uv": [0, 0] },
                        { "origin": [0, 0, 0], "size": [4, 4, 4], "uv": [0, 0] }
                      ]
                    }
                  ]
                }
              ]
            }
            """;
            await File.WriteAllTextAsync(geoPath, json);

            var loader = _serviceProvider.GetRequiredService<IModelLoadingService>();
            var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();

            var loadRes = await loader.LoadModelAsync(geoPath);
            Assert.True(loadRes.IsSuccess, loadRes.ErrorMessage);

            await viewportVm.LoadSceneModelAsync(loadRes.Value!, geoPath);
            await viewportVm.WaitForPendingSceneLoadAsync();

            Assert.True(viewportVm.BedrockWorkspace.HasInvalidCubeWarning);
            Assert.False(viewportVm.BedrockWorkspace.HasMissingTextureWarning);
            Assert.Equal(2, viewportVm.BedrockWorkspace.TotalCubes);
            Assert.Equal(1, viewportVm.BedrockWorkspace.ValidCubes);
            Assert.Equal(1, viewportVm.BedrockWorkspace.ErrorCubes);

            var validCube = viewportVm.BedrockWorkspace.Geometries[0].Bones[0].Cubes.Single();
            Assert.Equal("root_cube_1", validCube.Name);
            viewportVm.BedrockWorkspace.SelectCube(validCube);

            Assert.Equal(validCube.NodeId!.Value.ToString(), viewportVm.SelectedNodeId);
        });
    }

    [Fact]
    public async Task RoundTrip_TwoGeometriesWithDuplicateAndEmptyBones_PreservesEditsWithoutCrossContamination()
    {
        string geoPath = Path.Combine(_tempRoot, "multi_geo_dup_bones.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.first", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "arm", "pivot": [1, 0, 0], "cubes": [ { "origin": [1, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ] },
                { "name": "arm", "pivot": [2, 0, 0], "cubes": [ { "origin": [2, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ] },
                { "pivot": [3, 0, 0], "cubes": [ { "origin": [3, 0, 0], "size": [3, 3, 3], "uv": [0, 0] } ] }
              ]
            },
            {
              "description": { "identifier": "geometry.second", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "arm", "pivot": [4, 0, 0], "cubes": [ { "origin": [4, 0, 0], "size": [4, 4, 4], "uv": [0, 0] } ] },
                { "name": "hand", "parent": "arm", "pivot": [5, 0, 0], "cubes": [ { "origin": [5, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ] }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);
        Scene3D scene = readResult.Scene!;

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(scene, geoPath);

        Assert.Equal(2, vm.Geometries.Count);
        Assert.Equal(5, vm.TotalBones);

        // Edit Geo0 arm[1] (intra-geometry duplicate) and Geo1 arm (cross-geometry duplicate)
        vm.Geometries[0].Bones[1].Cubes[0].Origin = "22, 0, 0";
        vm.Geometries[1].Bones[0].Cubes[0].Origin = "44, 0, 0";

        var roundTrip = new SceneToBedrockGeometryConverter();
        var (exportedDoc, _) = roundTrip.Convert(scene);

        Assert.Equal(2, exportedDoc.Geometries.Count);
        Assert.Equal(new Vector3D(1, 0, 0), exportedDoc.Geometries[0].Bones[0].Cubes[0].Origin);
        Assert.Equal(new Vector3D(22, 0, 0), exportedDoc.Geometries[0].Bones[1].Cubes[0].Origin);
        Assert.Equal(new Vector3D(3, 0, 0), exportedDoc.Geometries[0].Bones[2].Cubes[0].Origin);
        Assert.Equal(new Vector3D(44, 0, 0), exportedDoc.Geometries[1].Bones[0].Cubes[0].Origin);
        Assert.Equal(new Vector3D(5, 0, 0), exportedDoc.Geometries[1].Bones[1].Cubes[0].Origin);
    }

    [Fact]
    public async Task RecalculateCubeMesh_UnderGermanCultureAndFractionalCoordinates_PreservesPrecisionAndRejectsNaN()
    {
        string geoPath = Path.Combine(_tempRoot, "precision_de_de.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.precision", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "origin": [1.25, 2.5, 3.75], "size": [2, 2, 2], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);
        Scene3D scene = readResult.Scene!;

        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var vm = new BedrockWorkspaceViewModel();
            vm.LoadFromScene(scene, geoPath);

            var cubeVm = vm.Geometries[0].Bones[0].Cubes[0];
            Assert.Equal("1.25, 2.5, 3.75", cubeVm.Origin);

            // Edit ONLY Size under de-DE culture; Origin must retain full [1.25, 2.5, 3.75] precision
            cubeVm.Size = "9, 9, 9";

            var roundTrip = new SceneToBedrockGeometryConverter();
            var (exportedDoc, _) = roundTrip.Convert(scene);
            var exportedCube = exportedDoc.Geometries[0].Bones[0].Cubes[0];

            Assert.Equal(new Vector3D(9, 9, 9), exportedCube.Size);
            Assert.Equal(new Vector3D(1.25, 2.5, 3.75), exportedCube.Origin);

            // Non-finite inputs must be safely rejected without throwing ArgumentException in JsonSerializer
            cubeVm.Origin = "NaN, 0, 0";
            cubeVm.Uv = "Infinity, 0";
            cubeVm.Inflate = float.NaN;

            var cubeNode = scene.Graph.FindNode(cubeVm.NodeId!.Value)!;
            Assert.All(cubeNode.Object!.Properties["Origin"].EnumerateArray(), e => Assert.True(double.IsFinite(e.GetDouble())));
            Assert.True(double.IsFinite(cubeNode.Object.Properties["Inflate"].GetDouble()));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task RecalculateCubeMesh_BoxUvEditAndPerFacePreservation_RoundTripsCleanly()
    {
        string geoPath = Path.Combine(_tempRoot, "uv_roundtrip.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.uv_rt", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] },
                    {
                      "origin": [4, 0, 0],
                      "size": [2, 2, 2],
                      "uv": {
                        "north": { "uv": [8, 8], "uv_size": [4, 4] }
                      }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);
        Scene3D scene = readResult.Scene!;

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(scene, geoPath);

        var boxCubeVm = vm.Geometries[0].Bones[0].Cubes[0];
        var perFaceCubeVm = vm.Geometries[0].Bones[0].Cubes[1];

        boxCubeVm.Uv = "32, 16";
        perFaceCubeVm.Size = "4, 4, 4";

        var roundTrip = new SceneToBedrockGeometryConverter();
        var (exportedDoc, _) = roundTrip.Convert(scene);

        var exportedBoxCube = exportedDoc.Geometries[0].Bones[0].Cubes[0];
        Assert.NotNull(exportedBoxCube.Uv);
        Assert.Equal(BedrockUvMode.BoxUv, exportedBoxCube.Uv!.Mode);
        Assert.Equal(new Vector2D(32, 16), exportedBoxCube.Uv.BoxUvOffset);

        var exportedPerFaceCube = exportedDoc.Geometries[0].Bones[0].Cubes[1];
        Assert.NotNull(exportedPerFaceCube.Uv);
        Assert.Equal(BedrockUvMode.PerFaceUv, exportedPerFaceCube.Uv!.Mode);
        Assert.True(exportedPerFaceCube.Uv.Faces.ContainsKey("north"));
        Assert.Equal(new Vector2D(8, 8), exportedPerFaceCube.Uv.Faces["north"].Uv);
    }

    [Fact]
    public async Task LoadFromScene_FourLevelBoneHierarchy_ReportsRecursiveTotalBoneCount()
    {
        string geoPath = Path.Combine(_tempRoot, "four_level_bones.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.four_levels", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "root", "pivot": [0, 0, 0] },
                { "name": "torso", "parent": "root", "pivot": [0, 10, 0] },
                { "name": "arm", "parent": "torso", "pivot": [4, 20, 0] },
                { "name": "hand", "parent": "arm", "pivot": [4, 12, 0], "cubes": [ { "origin": [3, 10, -1], "size": [2, 2, 2], "uv": [0, 0] } ] }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);

        var vm = new BedrockWorkspaceViewModel();
        vm.LoadFromScene(readResult.Scene!, geoPath);

        Assert.Equal(4, vm.TotalBones);
        Assert.Equal(4, vm.Geometries[0].TotalBoneCount);
    }

    [Fact]
    public async Task CheckHasSkinTexture_ResourcePackTwoLevelLayout_DiscoversGrandparentTexturesEntity()
    {
        string rpRoot = Path.Combine(_tempRoot, "resource_pack");
        string modelsEntityDir = Path.Combine(rpRoot, "models", "entity");
        string texturesEntityDir = Path.Combine(rpRoot, "textures", "entity");
        Directory.CreateDirectory(modelsEntityDir);
        Directory.CreateDirectory(texturesEntityDir);

        // Two unrelated PNGs must not falsely satisfy single-PNG fallback
        await File.WriteAllBytesAsync(Path.Combine(texturesEntityDir, "unrelated_a.png"), CreateMinimalPng());
        await File.WriteAllBytesAsync(Path.Combine(texturesEntityDir, "unrelated_b.png"), CreateMinimalPng());

        string geoPath = Path.Combine(modelsEntityDir, "my_mob.geo.json");
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.humanoid.guardian", "texture_width": 64, "texture_height": 64 },
              "bones": [
                { "name": "root", "pivot": [0, 0, 0], "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ] }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoPath, json);

        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(geoPath);
        Assert.True(readResult.IsSuccess, readResult.Error?.Message);

        var vmMissing = new BedrockWorkspaceViewModel();
        vmMissing.LoadFromScene(readResult.Scene!, null);
        Assert.True(vmMissing.HasMissingTextureWarning);
        Assert.Equal(0, vmMissing.TexturesFound);

        // Adding matching companion skin in ../../textures/entity/guardian.png must resolve via both null and explicit path
        await File.WriteAllBytesAsync(Path.Combine(texturesEntityDir, "guardian.png"), CreateMinimalPng());

        var vmNullPath = new BedrockWorkspaceViewModel();
        vmNullPath.LoadFromScene(readResult.Scene!, null);
        Assert.False(vmNullPath.HasMissingTextureWarning);
        Assert.Equal(1, vmNullPath.TexturesFound);
        Assert.Equal(0, vmNullPath.MissingTextures);

        var vmExplicitPath = new BedrockWorkspaceViewModel();
        vmExplicitPath.LoadFromScene(readResult.Scene!, geoPath);
        Assert.False(vmExplicitPath.HasMissingTextureWarning);
        Assert.Equal(1, vmExplicitPath.TexturesFound);
        Assert.Equal(0, vmExplicitPath.MissingTextures);
    }

    private static void RunOnStaThreadAsync(Func<Task> action)
    {
        ExceptionDispatchInfo? captured = null;
        using var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

            async void Start()
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    captured = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    done.Set();
                }
            }

            dispatcher.BeginInvoke(Start);
            Dispatcher.Run();
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait();
        thread.Join();

        captured?.Throw();
    }
}

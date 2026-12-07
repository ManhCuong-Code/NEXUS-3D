using System.IO;
using System.Numerics;
using System.Text;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.BedrockGeometry.Services;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using Xunit;

namespace NEXUS3D.Rendering.Integration.Tests;

public sealed class BedrockGeometryRenderIntegrationTests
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
    public async Task CompanionPngUsesGeometryFilenameWhenIdentifierAndOtherImagesDiffer()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string geo = Path.Combine(dir.FullName, "ThangMay.geo.json");
            File.Copy(GetFixturePath("bedrock_1_16_0_guardian.geo.json"), geo);
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/6XkAAAAASUVORK5CYII=");
            string skin = Path.Combine(dir.FullName, "ThangMay.png");
            File.WriteAllBytes(skin, png);
            File.WriteAllBytes(Path.Combine(dir.FullName, "skin.png"), png);
            var read = await new BedrockGeometryFormatParser().ReadFileAsync(geo);
            Assert.True(read.IsSuccess);
            var adapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
            var preview = adapter.Adapt(read.Scene!, RenderSettings.Default);
            foreach (var material in read.Scene!.Materials.Materials)
                Assert.Equal(skin, preview.Materials[material.Id.ToString()].DiffuseTexturePath);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ParseBedrockGeometryToRenderScene_AdaptsBonesAndGeometry()
    {
        string path = GetFixturePath("bedrock_1_16_0_guardian.geo.json");
        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(path);

        Assert.True(readResult.IsSuccess);
        Assert.NotNull(readResult.Scene);

        var boundsCalc = new BoundingBoxCalculator();
        var texLoader = new TextureLoader();
        var matAdapter = new MaterialRenderAdapter(texLoader);
        var sceneAdapter = new SceneRenderAdapter(matAdapter, boundsCalc);

        var renderScene = sceneAdapter.Adapt(readResult.Scene, RenderSettings.Default);

        Assert.NotNull(renderScene);
        Assert.NotEmpty(renderScene.RootNodes);
        Assert.True(renderScene.Skeletons.Count > 0 || renderScene.RootNodes.Any(n => n.Bones.Count > 0 || n.Meshes.Count > 0));
    }

    [Fact]
    public async Task ParseBedrockGeometryToRenderScene_NodeWorldTransforms_MatchUsmWorldMatricesAndBounds()
    {
        string path = GetFixturePath("bedrock_1_16_0_guardian.geo.json");
        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(path);

        Assert.True(readResult.IsSuccess);
        var usmScene = readResult.Scene!;

        var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var renderScene = sceneAdapter.Adapt(usmScene, RenderSettings.Default);

        static void VerifyNodeRecursive(SceneNode usmNode, RenderNode rNode)
        {
            var usmWorld = usmNode.GetWorldMatrix();
            var expectedOrigin = usmWorld.TransformPoint(Vector3D.Zero);
            Assert.Equal((float)expectedOrigin.X, rNode.WorldTransform.Translation.X, 3);
            Assert.Equal((float)expectedOrigin.Y, rNode.WorldTransform.Translation.Y, 3);
            Assert.Equal((float)expectedOrigin.Z, rNode.WorldTransform.Translation.Z, 3);

            if (rNode.Meshes.Count > 0 && rNode.Meshes[0].Positions.Length > 0)
            {
                var sampleLocal = rNode.Meshes[0].Positions[0];
                var renderWorldPt = Vector3.Transform(sampleLocal, rNode.WorldTransform);
                var usmWorldPt = usmWorld.TransformPoint(new Vector3D(sampleLocal.X, sampleLocal.Y, sampleLocal.Z));
                Assert.Equal((float)usmWorldPt.X, renderWorldPt.X, 3);
                Assert.Equal((float)usmWorldPt.Y, renderWorldPt.Y, 3);
                Assert.Equal((float)usmWorldPt.Z, renderWorldPt.Z, 3);

                Assert.True(renderWorldPt.X >= rNode.BoundsMin.X - 1e-3f && renderWorldPt.X <= rNode.BoundsMax.X + 1e-3f);
                Assert.True(renderWorldPt.Y >= rNode.BoundsMin.Y - 1e-3f && renderWorldPt.Y <= rNode.BoundsMax.Y + 1e-3f);
                Assert.True(renderWorldPt.Z >= rNode.BoundsMin.Z - 1e-3f && renderWorldPt.Z <= rNode.BoundsMax.Z + 1e-3f);
            }

            Assert.Equal(usmNode.Children.Count, rNode.Children.Count);
            int i = 0;
            foreach (var usmChild in usmNode.Children)
            {
                VerifyNodeRecursive(usmChild, rNode.Children[i++]);
            }
        }

        Assert.Equal(usmScene.Graph.Root.Children.Count, renderScene.RootNodes.Count);
        int idx = 0;
        foreach (var usmRootChild in usmScene.Graph.Root.Children)
        {
            VerifyNodeRecursive(usmRootChild, renderScene.RootNodes[idx++]);
        }
    }

    [Fact]
    public async Task ThreeLevelNestedBoneAndCubeHierarchy_MultiAxisZyxRotations_RenderTransformsAndBoundsMatch()
    {
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.nested_zyx", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [1, 2, 3],
                  "rotation": [10, 20, 30]
                },
                {
                  "name": "mid",
                  "parent": "root",
                  "pivot": [4, 6, 8],
                  "rotation": [15, -25, 35]
                },
                {
                  "name": "tip",
                  "parent": "mid",
                  "pivot": [5, 10, 9],
                  "rotation": [30, 60, 45],
                  "cubes": [
                    {
                      "origin": [4, 9, 8],
                      "size": [2, 4, 2],
                      "pivot": [5, 11, 9],
                      "rotation": [20, 40, -10],
                      "inflate": 0.25,
                      "uv": [0, 0]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var parser = new BedrockGeometryFormatParser();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var readResult = await parser.ReadAsync(ms);
        Assert.True(readResult.IsSuccess);
        Scene3D usmScene = readResult.Scene!;

        var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        RenderScene renderScene = sceneAdapter.Adapt(usmScene, RenderSettings.Default);

        SceneNode usmTipCube = usmScene.Graph.Traverse().Single(n => n.Name == "tip_cube_0");
        RenderNode renderTipCube = FindRenderNodeByName(renderScene.RootNodes, "tip_cube_0")!;
        Assert.NotNull(renderTipCube);

        // Verify column-to-row transpose invariant (M14 == M24 == M34 == 0, translation in M41..M43)
        Assert.Equal(0f, renderTipCube.WorldTransform.M14, 5);
        Assert.Equal(0f, renderTipCube.WorldTransform.M24, 5);
        Assert.Equal(0f, renderTipCube.WorldTransform.M34, 5);

        Matrix4x4D usmWorld = usmTipCube.GetWorldMatrix();
        Vector3 minPt = new(float.MaxValue);
        Vector3 maxPt = new(float.MinValue);

        foreach (Vector3 localPos in renderTipCube.Meshes[0].Positions)
        {
            Vector3 renderWorld = Vector3.Transform(localPos, renderTipCube.WorldTransform);
            Vector3D usmWorldPt = usmWorld.TransformPoint(new Vector3D(localPos.X, localPos.Y, localPos.Z));
            Assert.Equal((float)usmWorldPt.X, renderWorld.X, 3);
            Assert.Equal((float)usmWorldPt.Y, renderWorld.Y, 3);
            Assert.Equal((float)usmWorldPt.Z, renderWorld.Z, 3);

            minPt = Vector3.Min(minPt, renderWorld);
            maxPt = Vector3.Max(maxPt, renderWorld);
        }

        Assert.Equal(minPt.X, renderScene.BoundsMin.X, 3);
        Assert.Equal(minPt.Y, renderScene.BoundsMin.Y, 3);
        Assert.Equal(minPt.Z, renderScene.BoundsMin.Z, 3);
        Assert.Equal(maxPt.X, renderScene.BoundsMax.X, 3);
        Assert.Equal(maxPt.Y, renderScene.BoundsMax.Y, 3);
        Assert.Equal(maxPt.Z, renderScene.BoundsMax.Z, 3);
    }

    [Fact]
    public async Task Legacy180BindPoseRotation_IsReflectedInRenderNodeLocalTransform()
    {
        string path = GetFixturePath("bedrock_1_8_0_legacy.geo.json");
        var parser = new BedrockGeometryFormatParser();
        var readResult = await parser.ReadFileAsync(path);

        Assert.True(readResult.IsSuccess);
        var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var renderScene = sceneAdapter.Adapt(readResult.Scene!, RenderSettings.Default);

        RenderNode headNode = FindRenderNodeByName(renderScene.RootNodes, "head")!;
        Assert.NotNull(headNode);

        // LocalTransform must have non-identity rotation from bind_pose_rotation [5, 0, 0]
        Assert.NotEqual(Matrix4x4.CreateTranslation(headNode.LocalTransform.Translation), headNode.LocalTransform);

        QuaternionD expectedQ = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(new Vector3D(5.0, 0.0, 0.0));
        Vector3 expectedDir = expectedQ.RotateVector(Vector3D.UnitY) is var v ? new Vector3((float)v.X, (float)v.Y, (float)v.Z) : Vector3.UnitY;
        Vector3 actualDir = Vector3.TransformNormal(Vector3.UnitY, headNode.LocalTransform);
        Assert.Equal(expectedDir.X, actualDir.X, 4);
        Assert.Equal(expectedDir.Y, actualDir.Y, 4);
        Assert.Equal(expectedDir.Z, actualDir.Z, 4);
    }

    [Fact]
    public async Task MixedValidAndInvalidCubes_ParseToSceneAndAdapt_RendersValidCubesAndPreservesWarnings()
    {
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.mixed_render", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "pivot": ["bad", 0, 0], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [4, 6, 2], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var parser = new BedrockGeometryFormatParser();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var parseRes = await parser.ParseToSceneAsync(ms, new ParseOptions { StrictValidation = false });

        Assert.True(parseRes.IsSuccess, parseRes.Error.Message);
        var scene = parseRes.Value!;
        Assert.NotEmpty(scene.Metadata.Warnings);

        var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var renderScene = sceneAdapter.Adapt(scene, RenderSettings.Default);

        var cubeRenderNodes = CollectRenderNodes(renderScene.RootNodes)
            .Where(n => n.Meshes.Count > 0)
            .ToList();
        Assert.Single(cubeRenderNodes);
        Assert.Equal("root_cube_1", cubeRenderNodes[0].Name);
        Assert.True(renderScene.BoundsSize.X > 0 && renderScene.BoundsSize.Y > 0 && renderScene.BoundsSize.Z > 0);
    }

    [Fact]
    public async Task ReadFileAsync_PreservesFullSourcePathAndResolvesCompanionSkinTexture()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nexus3d_render_skin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string geoPath = Path.Combine(tempDir, "guardian.geo.json");
            File.Copy(GetFixturePath("bedrock_1_16_0_guardian.geo.json"), geoPath);

            string skinPath = Path.Combine(tempDir, "nexus_guardian.png");
            File.WriteAllBytes(skinPath,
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
            ]);

            var parser = new BedrockGeometryFormatParser();
            var readResult = await parser.ReadFileAsync(geoPath);

            Assert.True(readResult.IsSuccess);
            Assert.Equal(Path.GetFullPath(geoPath), readResult.Scene!.Metadata.Source?.OriginalFileName);

            var sceneAdapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
            var renderScene = sceneAdapter.Adapt(readResult.Scene, RenderSettings.Default);

            Assert.Contains(renderScene.Materials.Values,
                m => string.Equals(m.DiffuseTexturePath, skinPath, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static RenderNode? FindRenderNodeByName(IEnumerable<RenderNode> nodes, string name)
    {
        foreach (RenderNode node in CollectRenderNodes(nodes))
        {
            if (string.Equals(node.Name, name, StringComparison.Ordinal))
            {
                return node;
            }
        }
        return null;
    }

    private static IEnumerable<RenderNode> CollectRenderNodes(IEnumerable<RenderNode> nodes)
    {
        foreach (RenderNode node in nodes)
        {
            yield return node;
            foreach (RenderNode child in CollectRenderNodes(node.Children))
            {
                yield return child;
            }
        }
    }
}


using System.Text;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Parsing;
using NEXUS3D.Formats.BedrockGeometry.Services;
using NEXUS3D.Formats.Json.Abstractions;
using BedrockGeoModel = NEXUS3D.Formats.BedrockGeometry.Models.BedrockGeometry;

namespace NEXUS3D.BedrockGeometry.Tests;

public sealed class M4BedrockGeometryFixesTests
{
    private static string GetFixturePath(string fileName) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "Json", fileName));

    [Fact]
    public void BedrockRotationToUsmQuaternion_UsesZyxOrderAndRoundTripsMultiAxisAngles()
    {
        var bedrockEuler = new Vector3D(30.0, 60.0, 45.0);
        QuaternionD q = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(bedrockEuler);

        // Expected ZYX: qz(+45) * qy(-60) * qx(-30)
        var qx = QuaternionD.FromAxisAngle(Vector3D.UnitX, MathUtilities.DegreesToRadians(-30.0));
        var qy = QuaternionD.FromAxisAngle(Vector3D.UnitY, MathUtilities.DegreesToRadians(-60.0));
        var qz = QuaternionD.FromAxisAngle(Vector3D.UnitZ, MathUtilities.DegreesToRadians(45.0));
        QuaternionD expectedZyx = (qz * qy * qx).Normalize();

        Vector3D rotatedUnitX = q.RotateVector(Vector3D.UnitX);
        Vector3D expectedRotatedUnitX = expectedZyx.RotateVector(Vector3D.UnitX);
        Assert.Equal(expectedRotatedUnitX.X, rotatedUnitX.X, 6);
        Assert.Equal(expectedRotatedUnitX.Y, rotatedUnitX.Y, 6);
        Assert.Equal(expectedRotatedUnitX.Z, rotatedUnitX.Z, 6);

        // Verify exact worked numerical values: (0.353553, 0.353553, 0.866025)
        Assert.Equal(0.353553, rotatedUnitX.X, 4);
        Assert.Equal(0.353553, rotatedUnitX.Y, 4);
        Assert.Equal(0.866025, rotatedUnitX.Z, 4);

        // Must differ from YXZ order
        QuaternionD wrongYxz = QuaternionD.FromEulerAnglesDegrees(-30.0, -60.0, 45.0);
        Vector3D wrongRotated = wrongYxz.RotateVector(Vector3D.UnitX);
        Assert.True((rotatedUnitX - wrongRotated).Length() > 0.3);

        // Round-trip via SceneToBedrockGeometryConverter
        var doc = new BedrockGeometryDocument
        {
            FormatVersion = "1.16.0",
            SchemaFamily = BedrockGeometrySchemaFamily.Modern1160Plus,
            Geometries =
            [
                new BedrockGeoModel
                {
                    Description = new BedrockGeometryDescription
                    {
                        Identifier = "geometry.zyx_roundtrip",
                        TextureWidth = 64,
                        TextureHeight = 64
                    },
                    Bones =
                    [
                        new BedrockBone
                        {
                            Name = "arm",
                            Pivot = new Vector3D(-5, 20, 0),
                            Rotation = bedrockEuler,
                            HasExplicitRotation = true,
                            Cubes =
                            [
                                new BedrockCube
                                {
                                    Origin = new Vector3D(-7, 10, -2),
                                    Size = new Vector3D(4, 10, 4),
                                    Uv = BedrockCubeUv.CreateBoxUv(0, 0)
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var toScene = new BedrockGeometryToSceneConverter();
        var (scene, _) = toScene.Convert(doc);

        var armNode = scene.Graph.Traverse().Single(n => n.Name == "arm");
        var armRotated = armNode.LocalTransform.Rotation.RotateVector(Vector3D.UnitX);
        Assert.Equal(0.353553, armRotated.X, 4);
        Assert.Equal(0.353553, armRotated.Y, 4);
        Assert.Equal(0.866025, armRotated.Z, 4);

        // Strip snapshot to force synthesis / quaternion extraction path too
        var fromScene = new SceneToBedrockGeometryConverter();
        var (docRoundTrip, _) = fromScene.Convert(scene);
        Vector3D rtRot = docRoundTrip.Geometries[0].Bones[0].Rotation;
        Assert.Equal(30.0, rtRot.X, 3);
        Assert.Equal(60.0, rtRot.Y, 3);
        Assert.Equal(45.0, rtRot.Z, 3);
    }

    [Fact]
    public void BuildCubeMesh_WithCubePivotRotationInflateAndMirror_TransformsVerticesNormalsAndUvsAccurately()
    {
        var baseCube = new BedrockCube
        {
            Origin = new Vector3D(0, 0, 0),
            Size = new Vector3D(2, 4, 2),
            Pivot = new Vector3D(1, 2, 1),
            Rotation = new Vector3D(30, 60, 45),
            Inflate = 0.5,
            Mirror = false,
            Uv = BedrockCubeUv.CreateBoxUv(0, 0)
        };

        var mirroredCube = baseCube.DeepClone();
        mirroredCube.Mirror = true;

        var bone = new BedrockBone
        {
            Name = "part",
            Pivot = new Vector3D(1, 2, 1)
        };
        var desc = new BedrockGeometryDescription { TextureWidth = 64, TextureHeight = 64 };

        MeshData meshUnmirrored = BedrockCoordinateConverter.BuildCubeMesh(baseCube, bone, desc, "cube_a");
        MeshData meshMirrored = BedrockCoordinateConverter.BuildCubeMesh(mirroredCube, bone, desc, "cube_b");

        Assert.Equal(24, meshUnmirrored.Vertices.Count);
        Assert.Equal(6, meshUnmirrored.Faces.Count);

        // Cube bounds with inflate=0.5 around center (1,2,1) in Bedrock -> (-1, 2, 1) in USM:
        // half-extents = (1.5, 2.5, 1.5), max radius = sqrt(1.5^2 + 2.5^2 + 1.5^2) = sqrt(10.75)
        double expectedRadius = Math.Sqrt(1.5 * 1.5 + 2.5 * 2.5 + 1.5 * 1.5);
        foreach (Vertex v in meshUnmirrored.Vertices)
        {
            Assert.Equal(expectedRadius, v.Position.Length(), 4);
        }

        // First face is north: base normal (0, 0, -1) rotated by ZYX (30, 60, 45)
        QuaternionD expectedQ = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(baseCube.Rotation.Value);
        Vector3D expectedNorthNormal = expectedQ.RotateVector(new Vector3D(0, 0, -1)).Normalize();
        Vector3D actualNorthNormal = meshUnmirrored.Vertices[0].Normal!.Value;
        Assert.Equal(expectedNorthNormal.X, actualNorthNormal.X, 5);
        Assert.Equal(expectedNorthNormal.Y, actualNorthNormal.Y, 5);
        Assert.Equal(expectedNorthNormal.Z, actualNorthNormal.Z, 5);

        // Face winding must align with rotated vertex normal
        var v0 = meshUnmirrored.Vertices[0].Position;
        var v1 = meshUnmirrored.Vertices[1].Position;
        var v2 = meshUnmirrored.Vertices[2].Position;
        var faceNormal = Vector3D.Cross(v1 - v0, v2 - v0).Normalize();
        Assert.True(Vector3D.Dot(faceNormal, actualNorthNormal) > 0.999);

        // Mirror flips U horizontally without changing vertex positions
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(meshUnmirrored.Vertices[i].Position, meshMirrored.Vertices[i].Position);
        }
        Assert.Equal(meshUnmirrored.Vertices[0].TexCoord!.Value.X, meshMirrored.Vertices[3].TexCoord!.Value.X, 6);
        Assert.Equal(meshUnmirrored.Vertices[3].TexCoord!.Value.X, meshMirrored.Vertices[0].TexCoord!.Value.X, 6);
    }

    [Fact]
    public void Convert_Legacy180Fixture_AppliesBindPoseRotationUnlessExplicitRotationOverridesIt()
    {
        var parser = new BedrockGeometryParser();
        BedrockGeometryParseResult legacyParsed = parser.ParseFile(GetFixturePath("bedrock_1_8_0_legacy.geo.json"));
        Assert.False(legacyParsed.HasErrors);

        var headBone = legacyParsed.Document.Geometries[0].Bones.Single(b => b.Name == "head");
        Assert.False(headBone.HasExplicitRotation);
        Assert.Equal(new Vector3D(5.0, 0.0, 0.0), headBone.EffectiveRotation);

        var converter = new BedrockGeometryToSceneConverter();
        var (scene, _) = converter.Convert(legacyParsed.Document);

        var headNode = scene.Graph.Traverse().Single(n => n.Name == "head");
        QuaternionD expectedHeadRot = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(new Vector3D(5.0, 0.0, 0.0));
        Assert.Equal(expectedHeadRot.X, headNode.LocalTransform.Rotation.X, 5);
        Assert.Equal(expectedHeadRot.Y, headNode.LocalTransform.Rotation.Y, 5);
        Assert.Equal(expectedHeadRot.Z, headNode.LocalTransform.Rotation.Z, 5);
        Assert.Equal(expectedHeadRot.W, headNode.LocalTransform.Rotation.W, 5);
        Assert.Equal(new Vector3D(-5.0, 0.0, 0.0), scene.Skeletons[0].Bones.Single(b => b.Name == "head").BindRotationDegrees);

        // Explicit "rotation": [0, 0, 0] overrides "bind_pose_rotation": [5, 0, 0]
        const string explicitOverrideJson = """
        {
          "format_version": "1.8.0",
          "geometry.override_test": {
            "texturewidth": 64,
            "textureheight": 64,
            "bones": [
              {
                "name": "head",
                "pivot": [0, 24, 0],
                "rotation": [0, 0, 0],
                "bind_pose_rotation": [5, 0, 0],
                "cubes": [ { "origin": [-4, 24, -4], "size": [8, 8, 8], "uv": [0, 0] } ]
              }
            ]
          }
        }
        """;

        BedrockGeometryParseResult overrideParsed = parser.Parse(explicitOverrideJson);
        Assert.True(overrideParsed.Document.Geometries[0].Bones[0].HasExplicitRotation);
        Assert.Equal(Vector3D.Zero, overrideParsed.Document.Geometries[0].Bones[0].EffectiveRotation);

        var (overrideScene, _) = converter.Convert(overrideParsed.Document);
        var overrideHeadNode = overrideScene.Graph.Traverse().Single(n => n.Name == "head");
        Assert.Equal(QuaternionD.Identity, overrideHeadNode.LocalTransform.Rotation);
    }

    [Fact]
    public async Task Convert_NonStrictDuplicateEmptySelfParentAndCyclicBones_NeverThrowsAndKeepsAllValidCubes()
    {
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.bone_edge_cases", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "arm",
                  "pivot": [1, 2, 3],
                  "cubes": [ { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] } ]
                },
                {
                  "name": "arm",
                  "pivot": [4, 5, 6],
                  "cubes": [ { "origin": [4, 5, 6], "size": [2, 2, 2], "uv": [0, 0] } ]
                },
                {
                  "pivot": [0, 0, 0],
                  "cubes": [ { "origin": [1, 1, 1], "size": [1, 1, 1], "uv": [0, 0] } ]
                },
                {
                  "name": "",
                  "pivot": [0, 1, 0],
                  "cubes": [ { "origin": [2, 2, 2], "size": [1, 1, 1], "uv": [0, 0] } ]
                },
                {
                  "name": "self_bone",
                  "parent": "self_bone",
                  "pivot": [3, 4, 5],
                  "cubes": [ { "origin": [3, 4, 5], "size": [1, 1, 1], "uv": [0, 0] } ]
                },
                {
                  "name": "cyc_a",
                  "parent": "cyc_b",
                  "pivot": [1, 0, 0],
                  "cubes": [ { "origin": [1, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ]
                },
                {
                  "name": "cyc_b",
                  "parent": "cyc_a",
                  "pivot": [2, 0, 0],
                  "cubes": [ { "origin": [2, 0, 0], "size": [1, 1, 1], "uv": [0, 0] } ]
                }
              ]
            }
          ]
        }
        """;

        var formatParser = new BedrockGeometryFormatParser();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        BedrockGeometryReadResult readResult = await formatParser.ReadAsync(ms, BedrockMappingOptions.Default with { StrictMode = false });

        Assert.True(readResult.IsSuccess, readResult.Error?.Message);
        Assert.NotNull(readResult.Scene);
        Assert.NotNull(readResult.ConversionReport);

        var scene = readResult.Scene;
        var report = readResult.ConversionReport;

        Assert.Equal(7, report.BoneCount);
        Assert.Equal(7, report.SourceCubeCount);
        Assert.Equal(7, report.ValidCubeCount);
        Assert.Equal(0, report.InvalidCubeCount);
        Assert.Equal(7, report.GeneratedMeshCount);
        Assert.False(scene.Graph.ContainsCycle());

        // All 7 cubes must be wired into scene.Graph
        int graphCubeNodeCount = scene.Graph.Traverse().Count(n => n.Object?.Properties.ContainsKey("bedrock.cubeIndex") == true);
        Assert.Equal(7, graphCubeNodeCount);

        // Self-parent bone must keep its own pivot instead of (0,0,0)
        var selfNode = scene.Graph.Traverse().Single(n => n.Name == "self_bone");
        Assert.Equal(BedrockCoordinateConverter.BedrockPositionToUsm(new Vector3D(3, 4, 5)), selfNode.LocalTransform.Position);

        // Warnings must be preserved in scene.Metadata.Warnings
        Assert.Contains(scene.Metadata.Warnings, w => w.Message.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Message.Contains("empty", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Message.Contains("itself", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Message.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ParseToSceneAsync_MixedValidAndInvalidCubes_EmitsWarningsBuildsValidMeshesAndReportsExactCounts()
    {
        const string json = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.mixed_cubes", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "body",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    "not_an_object",
                    { "size": [2, 2, 2], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, -1, 2], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "pivot": ["bad", 0, 0], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "rotation": [0, "bad", 0], "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "inflate": "bad", "uv": [0, 0] },
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "uv": ["bad", 0] },
                    { "origin": [4, 0, 0], "size": [2, 4, 2], "uv": [16, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var formatParser = new BedrockGeometryFormatParser();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var parseRes = await formatParser.ParseToSceneAsync(ms, new Formats.Abstractions.ParseOptions { StrictValidation = false });

        Assert.True(parseRes.IsSuccess, parseRes.Error.Message);
        Scene3D scene = parseRes.Value!;

        var diagExt = scene.Metadata.Extensions["bedrock:diagnostics"];
        Assert.Equal(9, diagExt.Values["totalCubes"].GetInt32());
        Assert.Equal(9, diagExt.Values["sourceCubeCount"].GetInt32());
        Assert.Equal(2, diagExt.Values["validCubes"].GetInt32());
        Assert.Equal(7, diagExt.Values["errorCubes"].GetInt32());
        Assert.Equal(7, diagExt.Values["invalidCubeCount"].GetInt32());
        Assert.Equal(2, diagExt.Values["meshes"].GetInt32());
        Assert.Equal(2, diagExt.Values["generatedMeshCount"].GetInt32());

        // Only 2 valid cube SceneNodes should exist in scene.Graph
        var cubeNodes = scene.Graph.Traverse()
            .Where(n => n.Object?.Properties.ContainsKey("bedrock.cubeIndex") == true)
            .ToList();
        Assert.Equal(2, cubeNodes.Count);
        Assert.All(cubeNodes, n =>
        {
            Assert.Single(n.Object!.Meshes);
            Assert.All(n.Object.Meshes[0].Vertices, v => Assert.True(v.Position.IsFinite()));
        });

        // Explicit non-silent warnings in scene.Metadata.Warnings
        Assert.NotEmpty(scene.Metadata.Warnings);
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("body", StringComparison.Ordinal));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("origin", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("size", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("pivot", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("rotation", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("inflate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("uv", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Convert_NonFiniteOwningBoneInflateAndPolyMesh_EmitsWarningsWithoutCrashing()
    {
        var badBone = new BedrockBone
        {
            Name = "bad_bone",
            Pivot = new Vector3D(double.NaN, 0, 0),
            Inflate = double.NaN,
            Cubes =
            [
                new BedrockCube
                {
                    Origin = new Vector3D(0, 0, 0),
                    Size = new Vector3D(2, 2, 2),
                    Inflate = null // inherits NaN from owningBone.Inflate!
                },
                new BedrockCube
                {
                    Origin = new Vector3D(0, 0, 0),
                    Size = new Vector3D(2, 2, 2),
                    Inflate = 0.0 // overrides NaN bone inflate -> valid!
                }
            ],
            PolyMesh = new BedrockPolyMesh
            {
                Positions = [new Vector3D(double.NaN, 0, 0), new Vector3D(1, 0, 0), new Vector3D(0, 1, 0)],
                Polys = [[[0], [1], [2]]]
            }
        };

        Assert.False(badBone.Cubes[0].IsValidForConversion(badBone));
        Assert.Contains("inflate", badBone.Cubes[0].GetInvalidFields(badBone));
        Assert.True(badBone.Cubes[1].IsValidForConversion(badBone));

        var doc = new BedrockGeometryDocument
        {
            FormatVersion = "1.16.0",
            SchemaFamily = BedrockGeometrySchemaFamily.Modern1160Plus,
            Geometries =
            [
                new BedrockGeoModel
                {
                    Description = new BedrockGeometryDescription { Identifier = "geometry.nan_guards", TextureWidth = 64, TextureHeight = 64 },
                    Bones = [badBone]
                }
            ]
        };

        var converter = new BedrockGeometryToSceneConverter();
        var (scene, report) = converter.Convert(doc);

        Assert.Equal(2, report.SourceCubeCount);
        Assert.Equal(1, report.ValidCubeCount);
        Assert.Equal(1, report.InvalidCubeCount);
        Assert.Equal(1, report.GeneratedMeshCount);
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_CUBE" && w.Message.Contains("inflate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_POLYMESH");
    }

    [Fact]
    public async Task ReadAsync_StrictModeTrue_StillRejectsInvalidCubes()
    {
        const string invalidJson = """
        {
          "format_version": "1.16.0",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.strict_reject", "texture_width": 64, "texture_height": 64 },
              "bones": [
                {
                  "name": "root",
                  "pivot": [0, 0, 0],
                  "cubes": [
                    { "origin": [0, 0, 0], "size": [2, 2, 2], "pivot": ["bad", 0, 0], "uv": [0, 0] }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var formatParser = new BedrockGeometryFormatParser();
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(invalidJson));
        BedrockGeometryReadResult strictResult = await formatParser.ReadAsync(ms, BedrockMappingOptions.Default with { StrictMode = true });

        Assert.False(strictResult.IsSuccess);
        Assert.NotNull(strictResult.Error);
        Assert.Equal(JsonFormatErrorCodes.InvalidNumericValue, strictResult.Error!.Value.Code);
    }

    [Fact]
    public void Convert_ZeroLengthPolyMeshNormals_OmitsDegenerateNormalsWithWarningAndPassesSceneValidate()
    {
        var doc = new BedrockGeometryDocument
        {
            FormatVersion = "1.16.0",
            SchemaFamily = BedrockGeometrySchemaFamily.Modern1160Plus,
            Geometries =
            [
                new BedrockGeoModel
                {
                    Description = new BedrockGeometryDescription
                    {
                        Identifier = "geometry.zero_polymesh_normals",
                        TextureWidth = 64,
                        TextureHeight = 64
                    },
                    Bones =
                    [
                        new BedrockBone
                        {
                            Name = "indexed_poly",
                            Pivot = Vector3D.Zero,
                            PolyMesh = new BedrockPolyMesh
                            {
                                Positions = [new Vector3D(0, 0, 0), new Vector3D(1, 0, 0), new Vector3D(0, 1, 0)],
                                Normals = [Vector3D.Zero],
                                Uvs = [new Vector2D(0, 0), new Vector2D(1, 0), new Vector2D(0, 1)],
                                Polys = [[[0, 0, 0], [1, 0, 1], [2, 0, 2]]]
                            }
                        },
                        new BedrockBone
                        {
                            Name = "flat_poly",
                            Pivot = Vector3D.Zero,
                            PolyMesh = new BedrockPolyMesh
                            {
                                Positions = [new Vector3D(0, 0, 0), new Vector3D(1, 0, 0), new Vector3D(0, 1, 0)],
                                Normals = [Vector3D.Zero, Vector3D.Zero, Vector3D.Zero],
                                Uvs = [new Vector2D(0, 0), new Vector2D(1, 0), new Vector2D(0, 1)]
                            }
                        }
                    ]
                }
            ]
        };

        var converter = new BedrockGeometryToSceneConverter();
        var (scene, report) = converter.Convert(doc);

        Assert.Equal(2, report.GeneratedMeshCount);
        Assert.True(scene.Validate().IsValid, string.Join("; ", scene.Validate().Issues.Select(i => i.Message)));
        Assert.Contains(scene.Metadata.Warnings, w => w.Code == "BEDROCK_INVALID_POLYMESH");

        var polyMeshes = scene.Graph.Traverse()
            .Where(n => n.Object is not null)
            .SelectMany(n => n.Object!.Meshes)
            .ToList();
        Assert.Equal(2, polyMeshes.Count);
        Assert.All(polyMeshes, m => Assert.All(m.Vertices, v => Assert.Null(v.Normal)));
    }
}

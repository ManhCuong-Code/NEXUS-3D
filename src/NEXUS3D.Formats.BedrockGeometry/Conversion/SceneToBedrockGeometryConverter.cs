using System.Globalization;
using System.Text.Json;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Skeletons;
using NEXUS3D.Domain.Validation;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Parsing;

namespace NEXUS3D.Formats.BedrockGeometry.Conversion;

public interface ISceneToBedrockGeometryConverter
{
    (BedrockGeometryDocument Document, BedrockConversionReport Report) Convert(
        Scene3D scene,
        BedrockMappingOptions? options = null);
}

/// <summary>
/// Converts a Universal Scene Model (<see cref="Scene3D"/>) back into a <see cref="BedrockGeometryDocument"/>,
/// synchronizing any USM bone/locator edits while preserving Bedrock-specific cubes, UVs, and extension data,
/// or synthesizing Bedrock cuboid geometry from arbitrary USM meshes and voxel grids.
/// </summary>
public sealed class SceneToBedrockGeometryConverter : ISceneToBedrockGeometryConverter
{
    public (BedrockGeometryDocument Document, BedrockConversionReport Report) Convert(
        Scene3D scene,
        BedrockMappingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        options ??= BedrockMappingOptions.Default;

        var lossReport = new LossReport();
        var warnings = new List<WarningRecord>();
        var issues = new List<ValidationIssue>();

        BedrockGeometryDocument? document = null;

        if (scene.Metadata.Extensions.TryGetValue(BedrockGeometryToSceneConverter.ExtensionNamespace, out ExtensionData? ext) &&
            ext.Values.TryGetValue("documentSnapshot", out JsonElement snapshotElem))
        {
            var parser = new BedrockGeometryParser();
            BedrockGeometryParseResult parsed = parser.Parse(
                snapshotElem.GetRawText(),
                new BedrockGeometryReadOptions
                {
                    StrictMode = false,
                    PreserveExtensionData = options.PreserveRawData
                });

            document = parsed.Document;
            SynchronizeUsmSkeletonChanges(scene, document);
        }

        if (document is null)
        {
            document = SynthesizeFromUsmScene(scene, options, lossReport);
        }

        if (!string.IsNullOrWhiteSpace(options.TargetFormatVersion))
        {
            document.FormatVersion = options.TargetFormatVersion!;
            BedrockGeometrySchemaFamily targetFamily = BedrockGeometryDetector.ClassifyVersionString(document.FormatVersion);
            if (targetFamily != BedrockGeometrySchemaFamily.Unknown)
            {
                document.SchemaFamily = targetFamily;
            }
        }

        int totalBones = 0;
        int totalCubes = 0;
        int totalLocators = 0;
        int totalPolyMeshes = 0;
        int preservedExtensions = document.RootExtensionData.Count;

        foreach (Models.BedrockGeometry geo in document.Geometries)
        {
            preservedExtensions += geo.ExtensionData.Count + geo.Description.ExtensionData.Count;
            foreach (BedrockBone bone in geo.Bones)
            {
                totalBones++;
                totalCubes += bone.Cubes.Count;
                totalLocators += bone.Locators.Count;
                if (bone.PolyMesh is not null) totalPolyMeshes++;
                preservedExtensions += bone.ExtensionData.Count;
            }
        }

        lossReport.RecordSupported("BedrockGeometry", $"Prepared {document.Geometries.Count} Bedrock geometry definition(s) ({totalBones} bones, {totalCubes} cubes).");

        var report = new BedrockConversionReport
        {
            FormatVersion = document.FormatVersion,
            SchemaFamily = document.SchemaFamily,
            GeometryCount = document.Geometries.Count,
            BoneCount = totalBones,
            CubeCount = totalCubes,
            LocatorCount = totalLocators,
            PolyMeshCount = totalPolyMeshes,
            PreservedExtensionCount = preservedExtensions,
            LossReport = lossReport,
            Warnings = warnings,
            Issues = issues
        };

        return (document, report);
    }

    private static void SynchronizeUsmSkeletonChanges(Scene3D scene, BedrockGeometryDocument document)
    {
        var boneNodeByGeoBoneIndex = new Dictionary<(int GeometryIndex, int BoneOrderIndex), SceneNode>();
        var sceneNodeByName = new Dictionary<string, SceneNode>(StringComparer.Ordinal);
        foreach (var node in scene.Graph.Traverse())
        {
            var props = node.Object?.Properties;
            bool isCubeNode = props is not null &&
                              (props.ContainsKey("bedrock.cubeIndex") ||
                               props.ContainsKey("bedrock.validCubeIndex") ||
                               props.ContainsKey("CubeId") ||
                               props.ContainsKey("bedrock.cubeId"));

            if (!isCubeNode && props is not null && TryGetInt(props, "bedrock.boneOrderIndex", out int boneOrderIdx))
            {
                int geoIdx = TryGetInt(props, "bedrock.geometryIndex", out int gIdxProp) ? gIdxProp : 0;
                boneNodeByGeoBoneIndex.TryAdd((geoIdx, boneOrderIdx), node);
            }

            if (!isCubeNode)
            {
                sceneNodeByName.TryAdd(node.Name, node);
            }
        }

        for (int gIdx = 0; gIdx < document.Geometries.Count; gIdx++)
        {
            Models.BedrockGeometry geo = document.Geometries[gIdx];
            SkeletonData? skeleton = gIdx < scene.Skeletons.Count ? scene.Skeletons[gIdx] : null;

            var usmBoneByName = new Dictionary<string, BoneData>(StringComparer.Ordinal);
            var boneNames = new HashSet<string>(StringComparer.Ordinal);
            if (skeleton is not null)
            {
                foreach (BoneData b in skeleton.Bones)
                {
                    usmBoneByName.TryAdd(b.Name, b);
                    boneNames.Add(b.Name);
                }
            }

            foreach (BedrockBone b in geo.Bones)
            {
                if (!string.IsNullOrWhiteSpace(b.Name))
                {
                    boneNames.Add(b.Name);
                }
            }

            for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
            {
                BedrockBone bedrockBone = geo.Bones[bIdx];

                BoneData? usmBone = null;
                if (skeleton is not null)
                {
                    if (bIdx < skeleton.Bones.Count &&
                        (boneNodeByGeoBoneIndex.ContainsKey((gIdx, bIdx)) ||
                         skeleton.Bones.Count == geo.Bones.Count ||
                         string.Equals(skeleton.Bones[bIdx].Name, bedrockBone.Name, StringComparison.Ordinal)))
                    {
                        usmBone = skeleton.Bones[bIdx];
                    }
                    else if (!string.IsNullOrWhiteSpace(bedrockBone.Name))
                    {
                        usmBoneByName.TryGetValue(bedrockBone.Name, out usmBone);
                    }
                }

                if (usmBone is not null)
                {
                    bedrockBone.Pivot = BedrockCoordinateConverter.UsmPositionToBedrock(usmBone.Pivot);
                    bedrockBone.Rotation = BedrockCoordinateConverter.UsmEulerToBedrockRotation(usmBone.BindRotationDegrees);
                    bedrockBone.Binding = usmBone.BindingExpression;

                    foreach (BoneLocator usmLoc in usmBone.Locators)
                    {
                        if (bedrockBone.Locators.TryGetValue(usmLoc.Name, out BedrockLocator? existingLoc))
                        {
                            existingLoc.Offset = BedrockCoordinateConverter.UsmPositionToBedrock(usmLoc.Offset);
                            existingLoc.Rotation = usmLoc.RotationDegrees.HasValue
                                ? BedrockCoordinateConverter.UsmEulerToBedrockRotation(usmLoc.RotationDegrees.Value)
                                : null;
                            existingLoc.IgnoreInheritedScale = usmLoc.IgnoreInheritedScale;
                        }
                        else
                        {
                            bedrockBone.Locators[usmLoc.Name] = new BedrockLocator
                            {
                                Name = usmLoc.Name,
                                Offset = BedrockCoordinateConverter.UsmPositionToBedrock(usmLoc.Offset),
                                Rotation = usmLoc.RotationDegrees.HasValue
                                    ? BedrockCoordinateConverter.UsmEulerToBedrockRotation(usmLoc.RotationDegrees.Value)
                                    : null,
                                IgnoreInheritedScale = usmLoc.IgnoreInheritedScale,
                                IsObjectForm = usmLoc.RotationDegrees.HasValue || usmLoc.IgnoreInheritedScale.HasValue
                            };
                        }
                    }
                }

                // Match child cube nodes under the bone's own (gIdx, bIdx) SceneNode (name fallback only when index metadata is absent)
                SceneNode? boneNode = null;
                if (!boneNodeByGeoBoneIndex.TryGetValue((gIdx, bIdx), out boneNode) &&
                    boneNodeByGeoBoneIndex.Count == 0 &&
                    !string.IsNullOrWhiteSpace(bedrockBone.Name))
                {
                    sceneNodeByName.TryGetValue(bedrockBone.Name, out boneNode);
                }

                if (boneNode is not null)
                {
                    SynchronizeBoneCubes(boneNode, bedrockBone, boneNames);
                }
            }
        }
    }

    private static BedrockGeometryDocument SynthesizeFromUsmScene(
        Scene3D scene,
        BedrockMappingOptions options,
        LossReport lossReport)
    {
        string targetVersion = !string.IsNullOrWhiteSpace(options.TargetFormatVersion)
            ? options.TargetFormatVersion!
            : "1.12.0";

        BedrockGeometrySchemaFamily family = BedrockGeometryDetector.ClassifyVersionString(targetVersion);
        if (family == BedrockGeometrySchemaFamily.Unknown)
        {
            family = BedrockGeometrySchemaFamily.Intermediate1120;
        }

        string rawName = !string.IsNullOrWhiteSpace(scene.Name) ? scene.Name : "model";
        string identifier = rawName.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase)
            ? rawName
            : $"geometry.{SanitizeIdentifier(rawName)}";

        var geo = new Models.BedrockGeometry
        {
            Description = new BedrockGeometryDescription
            {
                Identifier = identifier,
                TextureWidth = 64,
                TextureHeight = 64,
                VisibleBoundsWidth = 2.0,
                VisibleBoundsHeight = 2.0,
                VisibleBoundsOffset = Vector3D.Zero
            }
        };

        if (scene.Skeletons.Count > 0)
        {
            SkeletonData skel = scene.Skeletons[0];
            var boneById = skel.Bones.ToDictionary(b => b.Id);
            var boneNames = skel.Bones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
            var sceneNodeByName = new Dictionary<string, SceneNode>(StringComparer.Ordinal);
            foreach (var node in scene.Graph.Traverse())
            {
                sceneNodeByName.TryAdd(node.Name, node);
            }

            foreach (BoneData usmBone in skel.Bones)
            {
                string? parentName = usmBone.ParentBoneId.HasValue && boneById.TryGetValue(usmBone.ParentBoneId.Value, out BoneData? parent)
                    ? parent.Name
                    : null;

                var bedrockBone = new BedrockBone
                {
                    Name = usmBone.Name,
                    Parent = parentName,
                    Pivot = BedrockCoordinateConverter.UsmPositionToBedrock(usmBone.Pivot),
                    Rotation = BedrockCoordinateConverter.UsmEulerToBedrockRotation(usmBone.BindRotationDegrees),
                    Binding = usmBone.BindingExpression
                };

                foreach (BoneLocator loc in usmBone.Locators)
                {
                    bedrockBone.Locators[loc.Name] = new BedrockLocator
                    {
                        Name = loc.Name,
                        Offset = BedrockCoordinateConverter.UsmPositionToBedrock(loc.Offset),
                        Rotation = loc.RotationDegrees.HasValue
                            ? BedrockCoordinateConverter.UsmEulerToBedrockRotation(loc.RotationDegrees.Value)
                            : null,
                        IgnoreInheritedScale = loc.IgnoreInheritedScale,
                        IsObjectForm = loc.RotationDegrees.HasValue || loc.IgnoreInheritedScale.HasValue
                    };
                }

                if (sceneNodeByName.TryGetValue(usmBone.Name, out SceneNode? boneNode))
                {
                    // Child cube nodes under bone node
                    var cubeNodes = boneNode.Children
                        .Where(child => IsCubeNode(child, boneNames))
                        .ToList();

                    if (cubeNodes.Count > 0)
                    {
                        foreach (var cubeNode in cubeNodes)
                        {
                            var extracted = ExtractCubeFromNode(cubeNode, bedrockBone);
                            if (extracted is not null)
                            {
                                bedrockBone.Cubes.Add(extracted);
                            }
                        }
                    }
                    else if (boneNode.Object is { Meshes.Count: > 0 } obj)
                    {
                        // Fallback: Direct meshes on bone node (skip converted polymeshes)
                        foreach (var mesh in obj.Meshes)
                        {
                            if (mesh.Name.EndsWith("_polymesh", StringComparison.OrdinalIgnoreCase)) continue;

                            var bounds = mesh.CalculateBounds();
                            if (bounds.IsValid)
                            {
                                bedrockBone.Cubes.Add(new BedrockCube
                                {
                                    Origin = BedrockCoordinateConverter.UsmPositionToBedrock(bounds.Min),
                                    Size = bounds.Size,
                                    Uv = BedrockCubeUv.CreateBoxUv(0, 0)
                                });
                            }
                        }
                    }
                }

                geo.Bones.Add(bedrockBone);
            }
        }

        if (geo.Bones.Count == 0)
        {
            var rootBone = new BedrockBone
            {
                Name = "root",
                Pivot = Vector3D.Zero
            };

            foreach (SceneNode node in scene.Graph.Traverse())
            {
                if (node.Object is null) continue;

                foreach (VoxelGrid grid in node.Object.VoxelGrids)
                {
                    foreach (Voxel v in grid.Voxels)
                    {
                        var state = v.State ?? (grid.Palette.TryGet(v.PaletteIndex, out var entry) ? entry?.State : null);
                        if (state is null || state.IsAir) continue;
                        geo.Description.TextureWidth = geo.Description.TextureHeight = MinecraftBlockColors.AtlasSize;
                        var pos = v.Position + grid.Origin;
                        var cube = new BedrockCube
                        {
                            Origin = new Vector3D(-1.0 - pos.X, pos.Y, pos.Z),
                            Size = new Vector3D(1, 1, 1),
                            Uv = MinecraftBlockColors.UvFor(state)
                        };
                        cube.ExtensionData.Set("nexus_block", JsonSerializer.SerializeToElement(state.GetCanonicalStateKey()));
                        rootBone.Cubes.Add(cube);
                    }
                }

                foreach (MeshData mesh in node.Object.Meshes)
                {
                    BoundingBox bounds = mesh.CalculateBounds();
                    if (bounds.IsValid)
                    {
                        rootBone.Cubes.Add(new BedrockCube
                        {
                            Origin = bounds.Min,
                            Size = bounds.Size,
                            Uv = BedrockCubeUv.CreateBoxUv(0, 0)
                        });
                        lossReport.RecordApproximated(
                            $"Mesh:{mesh.Name}",
                            $"Approximated polygon mesh '{mesh.Name}' as bounding Bedrock cube.");
                    }
                }
            }

            geo.Bones.Add(rootBone);
        }

        return new BedrockGeometryDocument
        {
            FormatVersion = targetVersion,
            SchemaFamily = family,
            Geometries = [geo]
        };
    }

    private static string SanitizeIdentifier(string name)
    {
        var chars = name
            .Trim()
            .ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '_' or '.' ? c : '_')
            .ToArray();
        string cleaned = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "model" : cleaned;
    }

    private static bool IsCubeNode(SceneNode node, IReadOnlySet<string>? boneNames = null)
    {
        if (node.Object is null) return false;
        var p = node.Object.Properties;
        if (p.ContainsKey("bedrock.cubeIndex") ||
            p.ContainsKey("bedrock.validCubeIndex") ||
            p.ContainsKey("CubeId") ||
            p.ContainsKey("bedrock.cubeId"))
        {
            return true;
        }
        if (p.ContainsKey("bedrock.boneOrderIndex")) return false;
        if (boneNames is not null && boneNames.Contains(node.Name)) return false;
        return p.ContainsKey("Origin") ||
               p.ContainsKey("bedrock.origin") ||
               node.Name.Contains("_cube_") ||
               node.Object.Meshes.Count > 0;
    }

    private static void SynchronizeBoneCubes(
        SceneNode boneNode,
        BedrockBone bedrockBone,
        IReadOnlySet<string> boneNames)
    {
        var cubeNodes = boneNode.Children
            .Where(child => IsCubeNode(child, boneNames))
            .ToList();

        if (bedrockBone.Cubes.Count == 0)
        {
            foreach (var cubeNode in cubeNodes)
            {
                var cube = ExtractCubeFromNode(cubeNode, bedrockBone);
                if (cube is not null)
                {
                    bedrockBone.Cubes.Add(cube);
                }
            }
            return;
        }

        var matchedCubeIndices = new HashSet<int>();
        for (int i = 0; i < cubeNodes.Count; i++)
        {
            var cubeNode = cubeNodes[i];
            int targetIdx = -1;
            if (cubeNode.Object is not null &&
                TryGetInt(cubeNode.Object.Properties, "bedrock.validCubeIndex", out int validIdx) &&
                validIdx >= 0 && validIdx < bedrockBone.Cubes.Count)
            {
                targetIdx = validIdx;
            }
            else if (cubeNode.Object is not null &&
                     TryGetInt(cubeNode.Object.Properties, "bedrock.cubeIndex", out int cIdx) &&
                     cIdx >= 0 && cIdx < bedrockBone.Cubes.Count)
            {
                targetIdx = cIdx;
            }
            else if (i < bedrockBone.Cubes.Count && !matchedCubeIndices.Contains(i))
            {
                targetIdx = i;
            }

            if (targetIdx >= 0 && targetIdx < bedrockBone.Cubes.Count)
            {
                matchedCubeIndices.Add(targetIdx);
                var existingCube = bedrockBone.Cubes[targetIdx];
                ApplyNodeEditsToCube(cubeNode, existingCube);
            }
            else
            {
                var newCube = ExtractCubeFromNode(cubeNode, bedrockBone);
                if (newCube is not null)
                {
                    bedrockBone.Cubes.Add(newCube);
                }
            }
        }
    }

    private static void ApplyNodeEditsToCube(SceneNode cubeNode, BedrockCube existingCube)
    {
        if (cubeNode.Object is { Properties.Count: > 0 } obj)
        {
            if (TryGetVector3D(obj.Properties, "Origin", out var o) ||
                TryGetVector3D(obj.Properties, "bedrock.origin", out o))
            {
                existingCube.Origin = o;
            }

            if (TryGetVector3D(obj.Properties, "Size", out var s) ||
                TryGetVector3D(obj.Properties, "bedrock.size", out s))
            {
                existingCube.Size = s;
            }

            if (TryGetVector3D(obj.Properties, "Pivot", out var p) ||
                TryGetVector3D(obj.Properties, "bedrock.pivot", out p))
            {
                existingCube.Pivot = p;
            }

            if (TryGetVector3D(obj.Properties, "Rotation", out var r) ||
                TryGetVector3D(obj.Properties, "bedrock.rotation", out r))
            {
                existingCube.Rotation = r;
            }

            if (TryGetDouble(obj.Properties, "Inflate", out double inf) ||
                TryGetDouble(obj.Properties, "bedrock.inflate", out inf))
            {
                existingCube.Inflate = inf;
            }

            if (TryGetBool(obj.Properties, "Mirror", out bool mir) ||
                TryGetBool(obj.Properties, "bedrock.mirror", out mir))
            {
                existingCube.Mirror = mir;
            }

            if (TryGetBoxUv(obj.Properties, out var boxUv) && boxUv is not null)
            {
                if (boxUv.Mode == BedrockUvMode.BoxUv)
                {
                    existingCube.Uv = boxUv;
                }
                else if (boxUv.Mode == BedrockUvMode.PerFaceUv && existingCube.Uv?.Mode != BedrockUvMode.PerFaceUv)
                {
                    existingCube.Uv = boxUv;
                }
            }
        }

        if (cubeNode.LocalTransform.Position != Vector3D.Zero)
        {
            var delta = BedrockCoordinateConverter.UsmPositionToBedrock(cubeNode.LocalTransform.Position);
            existingCube.Origin += delta;
        }

        if (cubeNode.LocalTransform.Rotation != QuaternionD.Identity)
        {
            var euler = QuaternionToEulerDegrees(cubeNode.LocalTransform.Rotation);
            existingCube.Rotation = BedrockCoordinateConverter.UsmEulerToBedrockRotation(euler);
        }
    }

    private static BedrockCube? ExtractCubeFromNode(SceneNode cubeNode, BedrockBone owningBone)
    {
        var obj = cubeNode.Object;
        Vector3D origin = Vector3D.Zero;
        Vector3D size = new(1, 1, 1);
        Vector3D? pivot = null;
        Vector3D? rotation = null;
        double? inflate = null;
        bool? mirror = null;
        BedrockCubeUv? uv = null;

        bool foundProperties = false;
        if (obj is not null && obj.Properties.Count > 0)
        {
            if (TryGetVector3D(obj.Properties, "Origin", out var o) ||
                TryGetVector3D(obj.Properties, "bedrock.origin", out o) ||
                TryGetVector3D(obj.Properties, "bedrock.rawOrigin", out o))
            {
                origin = o;
                foundProperties = true;
            }

            if (TryGetVector3D(obj.Properties, "Size", out var s) ||
                TryGetVector3D(obj.Properties, "bedrock.size", out s) ||
                TryGetVector3D(obj.Properties, "bedrock.rawSize", out s))
            {
                size = s;
                foundProperties = true;
            }

            if (TryGetVector3D(obj.Properties, "Pivot", out var p) ||
                TryGetVector3D(obj.Properties, "bedrock.pivot", out p) ||
                TryGetVector3D(obj.Properties, "bedrock.rawPivot", out p))
            {
                pivot = p;
            }

            if (TryGetVector3D(obj.Properties, "Rotation", out var r) ||
                TryGetVector3D(obj.Properties, "bedrock.rotation", out r) ||
                TryGetVector3D(obj.Properties, "bedrock.rawRotation", out r))
            {
                rotation = r;
            }

            if (TryGetDouble(obj.Properties, "Inflate", out double inf) ||
                TryGetDouble(obj.Properties, "bedrock.inflate", out inf))
            {
                inflate = inf;
            }

            if (TryGetBool(obj.Properties, "Mirror", out bool mir) ||
                TryGetBool(obj.Properties, "bedrock.mirror", out mir))
            {
                mirror = mir;
            }

            if (TryGetBoxUv(obj.Properties, out var boxUv))
            {
                uv = boxUv;
            }
        }

        if (!foundProperties && obj is { Meshes.Count: > 0 })
        {
            var firstMesh = obj.Meshes[0];
            var bounds = firstMesh.CalculateBounds();
            if (bounds.IsValid)
            {
                // Mesh vertices are in bone-local coordinates (corners - bone.Pivot); add owningBone.Pivot to recover model space
                origin = owningBone.Pivot + BedrockCoordinateConverter.UsmPositionToBedrock(bounds.Min);
                size = bounds.Size;
                uv = BedrockCubeUv.CreateBoxUv(0, 0);
                foundProperties = true;
            }
        }

        if (!foundProperties)
        {
            return null;
        }

        if (cubeNode.LocalTransform.Position != Vector3D.Zero)
        {
            var delta = BedrockCoordinateConverter.UsmPositionToBedrock(cubeNode.LocalTransform.Position);
            origin += delta;
        }

        uv ??= BedrockCubeUv.CreateBoxUv(0, 0);

        return new BedrockCube
        {
            Origin = origin,
            Size = size,
            Pivot = pivot,
            Rotation = rotation,
            Inflate = inflate,
            Mirror = mirror,
            Uv = uv
        };
    }

    private static bool TryGetInt(Dictionary<string, JsonElement> props, string key, out int value)
    {
        value = 0;
        if (props.TryGetValue(key, out var elem))
        {
            if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out value)) return true;
            if (elem.ValueKind == JsonValueKind.String && int.TryParse(elem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        }
        return false;
    }

    private static bool TryGetDouble(Dictionary<string, JsonElement> props, string key, out double value)
    {
        value = 0;
        if (props.TryGetValue(key, out var elem))
        {
            if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out value) && double.IsFinite(value)) return true;
            if (elem.ValueKind == JsonValueKind.String && double.TryParse(elem.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value)) return true;
        }
        return false;
    }

    private static bool TryGetBool(Dictionary<string, JsonElement> props, string key, out bool value)
    {
        value = false;
        if (props.TryGetValue(key, out var elem))
        {
            if (elem.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = elem.GetBoolean(); return true; }
            if (elem.ValueKind == JsonValueKind.String && bool.TryParse(elem.GetString(), out value)) return true;
        }
        return false;
    }

    private static bool TryGetVector3D(Dictionary<string, JsonElement> props, string key, out Vector3D vec)
    {
        vec = Vector3D.Zero;
        if (!props.TryGetValue(key, out var elem)) return false;

        if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() >= 3)
        {
            if (elem[0].TryGetDouble(out double x) &&
                elem[1].TryGetDouble(out double y) &&
                elem[2].TryGetDouble(out double z) &&
                double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
            {
                vec = new Vector3D(x, y, z);
                return true;
            }
            return false;
        }

        if (elem.ValueKind == JsonValueKind.String)
        {
            var parts = elem.GetString()?.Split(',', StringSplitOptions.TrimEntries);
            if (parts is { Length: >= 3 } &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
                double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
            {
                vec = new Vector3D(x, y, z);
                return true;
            }
        }

        return false;
    }

    private static bool TryGetBoxUv(Dictionary<string, JsonElement> props, out BedrockCubeUv? uv)
    {
        uv = null;
        if (props.TryGetValue("bedrock.boxUvOffset", out var elem) &&
            elem.ValueKind == JsonValueKind.Array &&
            elem.GetArrayLength() >= 2 &&
            elem[0].TryGetDouble(out double bx) &&
            elem[1].TryGetDouble(out double by) &&
            double.IsFinite(bx) && double.IsFinite(by))
        {
            uv = BedrockCubeUv.CreateBoxUv(bx, by);
            return true;
        }

        if (props.TryGetValue("UV", out var uvElem) || props.TryGetValue("bedrock.uv", out uvElem))
        {
            if (uvElem.ValueKind == JsonValueKind.String)
            {
                string text = uvElem.GetString() ?? "";
                if (text.StartsWith("PerFace", StringComparison.OrdinalIgnoreCase))
                {
                    uv = new BedrockCubeUv { Mode = BedrockUvMode.PerFaceUv };
                    return true;
                }

                var parts = text.Trim('[', ']').Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double u) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                    double.IsFinite(u) && double.IsFinite(v))
                {
                    uv = BedrockCubeUv.CreateBoxUv(u, v);
                    return true;
                }
            }
        }

        return false;
    }

    private static Vector3D QuaternionToEulerDegrees(QuaternionD q)
    {
        double sinr_cosp = 2 * (q.W * q.X + q.Y * q.Z);
        double cosr_cosp = 1 - 2 * (q.X * q.X + q.Y * q.Y);
        double roll = Math.Atan2(sinr_cosp, cosr_cosp);

        double sinp = 2 * (q.W * q.Y - q.Z * q.X);
        double pitch;
        if (Math.Abs(sinp) >= 1)
            pitch = Math.CopySign(Math.PI / 2, sinp);
        else
            pitch = Math.Asin(sinp);

        double siny_cosp = 2 * (q.W * q.Z + q.X * q.Y);
        double cosy_cosp = 1 - 2 * (q.Y * q.Y + q.Z * q.Z);
        double yaw = Math.Atan2(siny_cosp, cosy_cosp);

        return new Vector3D(
            MathUtilities.RadiansToDegrees(roll),
            MathUtilities.RadiansToDegrees(pitch),
            MathUtilities.RadiansToDegrees(yaw));
    }
}

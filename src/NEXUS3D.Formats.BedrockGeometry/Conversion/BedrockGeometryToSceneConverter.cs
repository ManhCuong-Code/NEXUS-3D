using System.Globalization;
using System.Text.Json;
using NEXUS3D.Domain.Coordinates;
using NEXUS3D.Domain.Materials;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Skeletons;
using NEXUS3D.Domain.Validation;
using NEXUS3D.Formats.BedrockGeometry.Exporting;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Parsing;
using NEXUS3D.Formats.Json.Abstractions;

namespace NEXUS3D.Formats.BedrockGeometry.Conversion;

public interface IBedrockGeometryToSceneConverter
{
    (Scene3D Scene, BedrockConversionReport Report) Convert(
        BedrockGeometryDocument document,
        BedrockMappingOptions? options = null,
        IReadOnlyList<BedrockGeometryDiagnostic>? parseDiagnostics = null);
}

/// <summary>
/// Converts a parsed <see cref="BedrockGeometryDocument"/> into a Universal Scene Model (<see cref="Scene3D"/>)
/// with hierarchical <see cref="SceneNode"/> rigs, <see cref="SkeletonData"/> (<see cref="BoneData"/> + <see cref="BoneLocator"/>),
/// <see cref="MeshData"/> for cubes and poly_meshes, and preserved extension metadata.
/// </summary>
public sealed class BedrockGeometryToSceneConverter : IBedrockGeometryToSceneConverter
{
    public const string ExtensionNamespace = "minecraft:bedrock_geometry";

    public (Scene3D Scene, BedrockConversionReport Report) Convert(
        BedrockGeometryDocument document,
        BedrockMappingOptions? options = null,
        IReadOnlyList<BedrockGeometryDiagnostic>? parseDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        options ??= BedrockMappingOptions.Default;

        var lossReport = new LossReport();
        var warnings = new List<WarningRecord>();
        var issues = new List<ValidationIssue>();

        if (parseDiagnostics is not null)
        {
            foreach (BedrockGeometryDiagnostic diag in parseDiagnostics)
            {
                var severity = diag.IsError ? ValidationSeverity.Error : ValidationSeverity.Warning;
                issues.Add(new ValidationIssue(diag.Code, diag.Message, severity, diag.JsonPath));
                if (!diag.IsError || !options.StrictMode)
                {
                    warnings.Add(new WarningRecord
                    {
                        Code = diag.Code,
                        Message = diag.Message,
                        SourceComponent = !string.IsNullOrWhiteSpace(diag.JsonPath)
                            ? diag.JsonPath
                            : nameof(BedrockGeometryToSceneConverter)
                    });
                }
            }
        }

        string primaryName = document.Geometries.FirstOrDefault()?.Description.Identifier ?? "geometry.bedrock";
        var scene = new Scene3D
        {
            Name = primaryName
        };

        scene.Metadata.Title = primaryName;
        scene.Metadata.Source = new SourceMetadata
        {
            OriginalFileName = options.SourceFileName,
            OriginalExtension = ".geo.json",
            OriginalFormatId = ExtensionNamespace,
            OriginalFormatVersion = document.FormatVersion,
            FileSizeBytes = options.SourceFileSizeBytes,
            SourceApplication = "NEXUS3D.Formats.BedrockGeometry",
            OriginalCoordinateSystem = CoordinateSystem.BedrockDefault
        };

        scene.Metadata.Formats.Add(new FormatMetadata(ExtensionNamespace, document.FormatVersion));
        scene.Metadata.ProvenanceHistory.Add(new DataProvenance(
            DataOriginKind.Imported,
            "NEXUS3D.Formats.BedrockGeometry",
            "BedrockGeometryToSceneConverter.Convert",
            $"Imported {document.Geometries.Count} Bedrock geometry definition(s) (format_version {document.FormatVersion})."));

        int totalBones = 0;
        int totalCubes = 0;
        int validCubes = 0;
        int errorCubes = 0;
        int cubesWithUv = 0;
        int bonesWithParent = 0;
        int totalLocators = 0;
        int totalPolyMeshes = 0;
        int generatedMeshes = 0;
        int totalFaces = 0;
        int totalVertices = 0;
        int totalTriangles = 0;
        int preservedExtensions = document.RootExtensionData.Count;

        var materialByName = new Dictionary<string, MaterialData>(StringComparer.OrdinalIgnoreCase);
        var attachedAsRootPerGeo = new List<bool[]>(document.Geometries.Count);

        for (int gIdx = 0; gIdx < document.Geometries.Count; gIdx++)
        {
            Models.BedrockGeometry geo = document.Geometries[gIdx];
            preservedExtensions += geo.ExtensionData.Count + geo.Description.ExtensionData.Count;

            string geoId = !string.IsNullOrWhiteSpace(geo.Description.Identifier)
                ? geo.Description.Identifier
                : $"geometry.model_{gIdx}";

            MaterialData defaultGeoMaterial = GetOrCreateMaterial(scene, materialByName, $"{geoId}_material");
            defaultGeoMaterial.CustomProperties["bedrock.textureWidth"] = JsonSerializer.SerializeToElement(geo.Description.TextureWidth);
            defaultGeoMaterial.CustomProperties["bedrock.textureHeight"] = JsonSerializer.SerializeToElement(geo.Description.TextureHeight);

            var geoRootObj = new SceneObject(geoId);
            var geoRootNode = new SceneNode(geoId, geoRootObj);
            scene.Graph.AddNode(scene.Graph.Root, geoRootNode);

            var skeleton = new SkeletonData(geoId);
            geoRootObj.SkeletonId = skeleton.Id;

            var bedrockBoneByName = new Dictionary<string, (BedrockBone Bone, int Index, Vector3D SafePivot)>(StringComparer.Ordinal);
            var boneIndexByRef = new Dictionary<BedrockBone, int>(ReferenceEqualityComparer.Instance);
            var safeBonePivots = new Vector3D[geo.Bones.Count];

            for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
            {
                BedrockBone bone = geo.Bones[bIdx];
                boneIndexByRef[bone] = bIdx;

                Vector3D safePivot = bone.Pivot.IsFinite() ? bone.Pivot : Vector3D.Zero;
                safeBonePivots[bIdx] = safePivot;

                if (!bone.Pivot.IsFinite())
                {
                    warnings.Add(new WarningRecord
                    {
                        Code = JsonFormatErrorCodes.InvalidNumericValue,
                        Message = $"Bone '{(!string.IsNullOrWhiteSpace(bone.Name) ? bone.Name : $"bone_{bIdx}")}' (index {bIdx}) has non-finite pivot; defaulting to [0, 0, 0].",
                        SourceComponent = $"{geoId}.bones[{bIdx}].pivot"
                    });
                }

                if (string.IsNullOrWhiteSpace(bone.Name))
                {
                    warnings.Add(new WarningRecord
                    {
                        Code = JsonFormatErrorCodes.MissingRequiredProperty,
                        Message = $"Bone at index {bIdx} in geometry '{geoId}' has an empty or missing 'name'; using fallback 'bone_{bIdx}'.",
                        SourceComponent = $"{geoId}.bones[{bIdx}].name"
                    });
                }
                else if (!bedrockBoneByName.TryAdd(bone.Name, (bone, bIdx, safePivot)))
                {
                    warnings.Add(new WarningRecord
                    {
                        Code = JsonFormatErrorCodes.DuplicateIdentifierOrCoordinate,
                        Message = $"Duplicate bone name '{bone.Name}' at index {bIdx} in geometry '{geoId}'.",
                        SourceComponent = $"{geoId}.bones[{bIdx}].name"
                    });
                }
            }

            // Pre-allocate BoneData & SceneNode for every bone in original declaration order
            var boneDataByIndex = new BoneData[geo.Bones.Count];
            var boneNodeByIndex = new SceneNode[geo.Bones.Count];
            var boneUsmPivots = new Vector3D[geo.Bones.Count];
            var boneIsAttachedAsRoot = new bool[geo.Bones.Count];

            for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
            {
                BedrockBone bone = geo.Bones[bIdx];
                totalBones++;
                preservedExtensions += bone.ExtensionData.Count;

                if (!string.IsNullOrWhiteSpace(bone.Parent))
                {
                    bonesWithParent++;
                }

                string boneName = !string.IsNullOrWhiteSpace(bone.Name) ? bone.Name : $"bone_{bIdx}";
                Vector3D safeBonePivot = safeBonePivots[bIdx];

                Vector3D rawEffectiveRot = bone.EffectiveRotation;
                Vector3D safeBoneRot = rawEffectiveRot.IsFinite() ? rawEffectiveRot : Vector3D.Zero;
                if (!rawEffectiveRot.IsFinite())
                {
                    warnings.Add(new WarningRecord
                    {
                        Code = JsonFormatErrorCodes.InvalidNumericValue,
                        Message = $"Bone '{boneName}' (index {bIdx}) has non-finite rotation; defaulting to [0, 0, 0].",
                        SourceComponent = $"{geoId}.bones[{bIdx}].rotation"
                    });
                }

                Vector3D usmPivot = BedrockCoordinateConverter.BedrockPositionToUsm(safeBonePivot);
                Vector3D usmRotEuler = BedrockCoordinateConverter.BedrockRotationToUsmEuler(safeBoneRot);
                QuaternionD usmRotQuat = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(safeBoneRot);
                boneUsmPivots[bIdx] = usmPivot;

                // Hierarchical local transform:
                // - Root bone (or self/missing parent): local position is bone.pivot in USM space
                // - Child bone: local position is (bone.pivot - parent.pivot) in USM space
                bool isSelfParent = !string.IsNullOrWhiteSpace(bone.Parent) &&
                                    !string.IsNullOrWhiteSpace(bone.Name) &&
                                    string.Equals(bone.Parent, bone.Name, StringComparison.Ordinal);

                Vector3D localPosition;
                if (isSelfParent)
                {
                    localPosition = usmPivot;
                    warnings.Add(new WarningRecord
                    {
                        Code = JsonFormatErrorCodes.BrokenReferenceOrHierarchy,
                        Message = $"Bone '{boneName}' (index {bIdx}) references itself as parent; attaching as root bone.",
                        SourceComponent = $"{geoId}.bones[{bIdx}].parent"
                    });
                }
                else if (!string.IsNullOrWhiteSpace(bone.Parent) &&
                         bedrockBoneByName.TryGetValue(bone.Parent, out var parentEntry) &&
                         parentEntry.Index != bIdx)
                {
                    localPosition = BedrockCoordinateConverter.BedrockPositionToUsm(safeBonePivot - parentEntry.SafePivot);
                }
                else
                {
                    localPosition = usmPivot;
                    if (!string.IsNullOrWhiteSpace(bone.Parent))
                    {
                        warnings.Add(new WarningRecord
                        {
                            Code = JsonFormatErrorCodes.BrokenReferenceOrHierarchy,
                            Message = $"Bone '{boneName}' (index {bIdx}) references missing parent '{bone.Parent}'; attaching as root bone.",
                            SourceComponent = $"{geoId}.bones[{bIdx}].parent"
                        });
                    }
                }

                var boneTransform = new Transform3D(localPosition, usmRotQuat, Vector3D.One);

                var usmBone = new BoneData(boneName)
                {
                    Pivot = usmPivot,
                    BindRotationDegrees = usmRotEuler,
                    BindingExpression = bone.Binding,
                    LocalTransform = boneTransform.DeepClone()
                };

                foreach ((string locName, BedrockLocator locator) in bone.Locators)
                {
                    totalLocators++;
                    preservedExtensions += locator.ExtensionData.Count;
                    Vector3D safeLocOffset = locator.Offset.IsFinite() ? locator.Offset : Vector3D.Zero;
                    Vector3D? safeLocRot = locator.Rotation.HasValue && locator.Rotation.Value.IsFinite()
                        ? locator.Rotation
                        : null;
                    if (!locator.HasValidCoordinates)
                    {
                        warnings.Add(new WarningRecord
                        {
                            Code = JsonFormatErrorCodes.InvalidNumericValue,
                            Message = $"Locator '{locName}' on bone '{boneName}' has non-finite offset or rotation; clamping invalid values.",
                            SourceComponent = $"{geoId}.bones[{bIdx}].locators['{locName}']"
                        });
                    }

                    usmBone.Locators.Add(new BoneLocator(
                        locName,
                        BedrockCoordinateConverter.BedrockPositionToUsm(safeLocOffset),
                        safeLocRot.HasValue
                            ? BedrockCoordinateConverter.BedrockRotationToUsmEuler(safeLocRot.Value)
                            : null,
                        locator.IgnoreInheritedScale));
                }

                var boneSceneObj = new SceneObject(boneName)
                {
                    SkeletonId = skeleton.Id
                };
                boneSceneObj.Properties["bedrock.geometryIndex"] = JsonSerializer.SerializeToElement(gIdx);
                boneSceneObj.Properties["bedrock.boneOrderIndex"] = JsonSerializer.SerializeToElement(bIdx);
                boneSceneObj.Properties["bedrock.rawPivot"] = JsonSerializer.SerializeToElement(new[] { safeBonePivot.X, safeBonePivot.Y, safeBonePivot.Z });
                boneSceneObj.Properties["bedrock.rawRotation"] = JsonSerializer.SerializeToElement(new[] { safeBoneRot.X, safeBoneRot.Y, safeBoneRot.Z });

                var boneNode = new SceneNode(boneName, boneSceneObj)
                {
                    LocalTransform = boneTransform,
                    IsVisible = bone.NeverRender != true
                };

                if (bone.MalformedCubeEntryCount > 0)
                {
                    totalCubes += bone.MalformedCubeEntryCount;
                    errorCubes += bone.MalformedCubeEntryCount;

                    IEnumerable<int> malIndices = bone.MalformedCubeIndices.Count == bone.MalformedCubeEntryCount
                        ? bone.MalformedCubeIndices
                        : Enumerable.Range(0, bone.MalformedCubeEntryCount);

                    foreach (int malIdx in malIndices)
                    {
                        string malMsg = $"Bone '{boneName}' cube index {malIdx} is malformed (not a JSON object) and was skipped; valid cubes were still built.";
                        warnings.Add(new WarningRecord
                        {
                            Code = "BEDROCK_INVALID_CUBE",
                            Message = malMsg,
                            SourceComponent = $"{geoId}.bones[{bIdx}].cubes[{malIdx}]"
                        });
                        issues.Add(new ValidationIssue(
                            "BEDROCK_INVALID_CUBE",
                            malMsg,
                            options.StrictMode ? ValidationSeverity.Error : ValidationSeverity.Warning,
                            $"{geoId}.bones[{bIdx}].cubes[{malIdx}]"));
                    }
                }

                if (options.GenerateCubeMeshes)
                {
                    BedrockBone effectiveBoneForMesh = bone.Pivot.IsFinite()
                        ? bone
                        : new BedrockBone
                        {
                            Name = boneName,
                            Parent = bone.Parent,
                            Pivot = safeBonePivot,
                            Rotation = safeBoneRot,
                            Mirror = bone.Mirror,
                            Inflate = bone.Inflate
                        };

                    int validCubeIndexInBone = 0;

                    for (int cIdx = 0; cIdx < bone.Cubes.Count; cIdx++)
                    {
                        BedrockCube cube = bone.Cubes[cIdx];
                        totalCubes++;
                        preservedExtensions += cube.ExtensionData.Count;

                        if (cube.Uv is not null)
                        {
                            cubesWithUv++;
                            preservedExtensions += cube.Uv.ExtensionData.Count;
                            foreach (BedrockFaceUv fUv in cube.Uv.Faces.Values)
                            {
                                preservedExtensions += fUv.ExtensionData.Count;
                                if (!string.IsNullOrWhiteSpace(fUv.MaterialInstance))
                                {
                                    GetOrCreateMaterial(scene, materialByName, fUv.MaterialInstance!);
                                }
                            }
                        }

                        IReadOnlyList<string> invalidFields = cube.GetInvalidFields(bone);
                        if (invalidFields.Count > 0)
                        {
                            errorCubes++;
                            string fieldsList = string.Join(", ", invalidFields);
                            string invalidMsg = $"Bone '{boneName}' cube index {cIdx} is invalid or incomplete (invalid/missing: {fieldsList}) and was skipped; valid cubes were still built.";
                            warnings.Add(new WarningRecord
                            {
                                Code = "BEDROCK_INVALID_CUBE",
                                Message = invalidMsg,
                                SourceComponent = $"{geoId}.bones[{bIdx}].cubes[{cIdx}]"
                            });
                            issues.Add(new ValidationIssue(
                                "BEDROCK_INVALID_CUBE",
                                invalidMsg,
                                options.StrictMode ? ValidationSeverity.Error : ValidationSeverity.Warning,
                                $"{geoId}.bones[{bIdx}].cubes[{cIdx}]"));
                            continue;
                        }

                        validCubes++;

                        MaterialData cubeMat = !string.IsNullOrWhiteSpace(bone.Material)
                            ? GetOrCreateMaterial(scene, materialByName, bone.Material!)
                            : defaultGeoMaterial;

                        string cubeName = $"{boneName}_cube_{cIdx}";
                        if (cube.ExtensionData.TryGet("name", out var extNameElem) &&
                            extNameElem.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(extNameElem.GetString()))
                        {
                            cubeName = extNameElem.GetString()!;
                        }

                        MeshData cubeMesh = BedrockCoordinateConverter.BuildCubeMesh(
                            cube,
                            effectiveBoneForMesh,
                            geo.Description,
                            cubeName,
                            cubeMat.Id);

                        totalFaces += cubeMesh.Faces.Count;
                        totalVertices += cubeMesh.Vertices.Count;
                        totalTriangles += cubeMesh.Faces.Sum(f => Math.Max(0, f.VertexIndices.Count - 2));

                        var cubeSceneObj = new SceneObject(cubeName)
                        {
                            SkeletonId = skeleton.Id
                        };
                        cubeSceneObj.Meshes.Add(cubeMesh);
                        foreach (var key in new[] { "nexus_block", "color" })
                            if (cube.ExtensionData.TryGet(key, out var value))
                                cubeSceneObj.Properties[key] = value;

                        Guid cubeId = cubeSceneObj.Id;
                        Vector3D cubePivot = cube.Pivot ?? safeBonePivot;
                        Vector3D cubeRotation = cube.Rotation ?? Vector3D.Zero;
                        double cubeInflate = cube.Inflate ?? bone.Inflate ?? 0.0;
                        bool cubeMirror = cube.Mirror ?? bone.Mirror ?? false;
                        string uvDescription = cube.Uv?.Mode == BedrockUvMode.PerFaceUv
                            ? "PerFace"
                            : (cube.Uv?.Mode == BedrockUvMode.BoxUv
                                ? $"[{cube.Uv.BoxUvOffset.X.ToString("G15", CultureInfo.InvariantCulture)}, {cube.Uv.BoxUvOffset.Y.ToString("G15", CultureInfo.InvariantCulture)}]"
                                : "None");

                        // Full cube metadata properties
                        cubeSceneObj.Properties["CubeId"] = JsonSerializer.SerializeToElement(cubeId.ToString());
                        cubeSceneObj.Properties["Name"] = JsonSerializer.SerializeToElement(cubeName);
                        cubeSceneObj.Properties["GeometryId"] = JsonSerializer.SerializeToElement(geoId);
                        cubeSceneObj.Properties["BoneId"] = JsonSerializer.SerializeToElement(usmBone.Id.ToString());
                        cubeSceneObj.Properties["BoneName"] = JsonSerializer.SerializeToElement(boneName);
                        cubeSceneObj.Properties["ParentBone"] = JsonSerializer.SerializeToElement(bone.Parent ?? string.Empty);
                        cubeSceneObj.Properties["Origin"] = JsonSerializer.SerializeToElement(new[] { cube.Origin.X, cube.Origin.Y, cube.Origin.Z });
                        cubeSceneObj.Properties["Size"] = JsonSerializer.SerializeToElement(new[] { cube.Size.X, cube.Size.Y, cube.Size.Z });
                        cubeSceneObj.Properties["Pivot"] = JsonSerializer.SerializeToElement(new[] { cubePivot.X, cubePivot.Y, cubePivot.Z });
                        cubeSceneObj.Properties["Rotation"] = JsonSerializer.SerializeToElement(new[] { cubeRotation.X, cubeRotation.Y, cubeRotation.Z });
                        cubeSceneObj.Properties["UV"] = JsonSerializer.SerializeToElement(uvDescription);
                        cubeSceneObj.Properties["Inflate"] = JsonSerializer.SerializeToElement(cubeInflate);
                        cubeSceneObj.Properties["Mirror"] = JsonSerializer.SerializeToElement(cubeMirror);
                        cubeSceneObj.Properties["Material"] = JsonSerializer.SerializeToElement(cubeMat.Name);

                        cubeSceneObj.Properties["bedrock.geometryIndex"] = JsonSerializer.SerializeToElement(gIdx);
                        cubeSceneObj.Properties["bedrock.boneOrderIndex"] = JsonSerializer.SerializeToElement(bIdx);
                        cubeSceneObj.Properties["bedrock.cubeId"] = JsonSerializer.SerializeToElement(cubeId.ToString());
                        cubeSceneObj.Properties["bedrock.cubeIndex"] = JsonSerializer.SerializeToElement(cIdx);
                        cubeSceneObj.Properties["bedrock.validCubeIndex"] = JsonSerializer.SerializeToElement(validCubeIndexInBone);
                        cubeSceneObj.Properties["bedrock.name"] = JsonSerializer.SerializeToElement(cubeName);
                        cubeSceneObj.Properties["bedrock.geometryId"] = JsonSerializer.SerializeToElement(geoId);
                        cubeSceneObj.Properties["bedrock.boneId"] = JsonSerializer.SerializeToElement(usmBone.Id.ToString());
                        cubeSceneObj.Properties["bedrock.boneName"] = JsonSerializer.SerializeToElement(boneName);
                        cubeSceneObj.Properties["bedrock.parentBone"] = JsonSerializer.SerializeToElement(bone.Parent ?? string.Empty);
                        cubeSceneObj.Properties["bedrock.origin"] = JsonSerializer.SerializeToElement(new[] { cube.Origin.X, cube.Origin.Y, cube.Origin.Z });
                        cubeSceneObj.Properties["bedrock.rawOrigin"] = JsonSerializer.SerializeToElement(new[] { cube.Origin.X, cube.Origin.Y, cube.Origin.Z });
                        cubeSceneObj.Properties["bedrock.size"] = JsonSerializer.SerializeToElement(new[] { cube.Size.X, cube.Size.Y, cube.Size.Z });
                        cubeSceneObj.Properties["bedrock.rawSize"] = JsonSerializer.SerializeToElement(new[] { cube.Size.X, cube.Size.Y, cube.Size.Z });
                        cubeSceneObj.Properties["bedrock.pivot"] = JsonSerializer.SerializeToElement(new[] { cubePivot.X, cubePivot.Y, cubePivot.Z });
                        cubeSceneObj.Properties["bedrock.rawPivot"] = JsonSerializer.SerializeToElement(new[] { cubePivot.X, cubePivot.Y, cubePivot.Z });
                        cubeSceneObj.Properties["bedrock.rotation"] = JsonSerializer.SerializeToElement(new[] { cubeRotation.X, cubeRotation.Y, cubeRotation.Z });
                        cubeSceneObj.Properties["bedrock.rawRotation"] = JsonSerializer.SerializeToElement(new[] { cubeRotation.X, cubeRotation.Y, cubeRotation.Z });
                        cubeSceneObj.Properties["bedrock.uv"] = JsonSerializer.SerializeToElement(uvDescription);
                        cubeSceneObj.Properties["bedrock.uvMode"] = JsonSerializer.SerializeToElement(cube.Uv?.Mode.ToString() ?? "None");
                        if (cube.Uv?.Mode == BedrockUvMode.BoxUv)
                        {
                            cubeSceneObj.Properties["bedrock.boxUvOffset"] = JsonSerializer.SerializeToElement(new[] { cube.Uv.BoxUvOffset.X, cube.Uv.BoxUvOffset.Y });
                        }
                        cubeSceneObj.Properties["bedrock.inflate"] = JsonSerializer.SerializeToElement(cubeInflate);
                        cubeSceneObj.Properties["bedrock.mirror"] = JsonSerializer.SerializeToElement(cubeMirror);
                        cubeSceneObj.Properties["bedrock.material"] = JsonSerializer.SerializeToElement(cubeMat.Name);

                        var cubeNode = new SceneNode(cubeName, cubeSceneObj)
                        {
                            LocalTransform = Transform3D.Identity(),
                            IsVisible = bone.NeverRender != true
                        };

                        boneNode.AddChild(cubeNode);
                        generatedMeshes++;
                        validCubeIndexInBone++;
                    }

                    if (bone.PolyMesh is { Positions.Count: > 0 } polyMesh)
                    {
                        totalPolyMeshes++;
                        preservedExtensions += polyMesh.ExtensionData.Count;
                        MeshData? convertedPoly = BuildPolyMesh(polyMesh, $"{boneName}_polymesh", defaultGeoMaterial.Id, safeBonePivot, boneName, $"{geoId}.bones[{bIdx}]", warnings);
                        if (convertedPoly is not null)
                        {
                            totalFaces += convertedPoly.Faces.Count;
                            totalVertices += convertedPoly.Vertices.Count;
                            totalTriangles += convertedPoly.Faces.Sum(f => Math.Max(0, f.VertexIndices.Count - 2));

                            boneSceneObj.Meshes.Add(convertedPoly);
                            generatedMeshes++;
                        }
                    }
                }
                else
                {
                    totalCubes += bone.Cubes.Count;
                    foreach (BedrockCube cube in bone.Cubes)
                    {
                        if (cube.IsValidForConversion(bone)) validCubes++;
                        else errorCubes++;
                    }
                    if (bone.PolyMesh is not null) totalPolyMeshes++;
                }

                skeleton.Bones.Add(usmBone);
                boneDataByIndex[bIdx] = usmBone;
                boneNodeByIndex[bIdx] = boneNode;
            }

            // Wire parent-child relationships using topological order so out-of-order parent declarations work seamlessly
            var wiredIndices = new bool[geo.Bones.Count];
            var wiringOrder = new List<int>(geo.Bones.Count);
            foreach (BedrockBone topoBone in geo.GetTopologicalBones())
            {
                if (boneIndexByRef.TryGetValue(topoBone, out int topoIdx) && !wiredIndices[topoIdx])
                {
                    wiringOrder.Add(topoIdx);
                    wiredIndices[topoIdx] = true;
                }
            }

            for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
            {
                if (!wiredIndices[bIdx])
                {
                    wiringOrder.Add(bIdx);
                }
            }

            foreach (int bIdx in wiringOrder)
            {
                BedrockBone bone = geo.Bones[bIdx];
                BoneData childBoneData = boneDataByIndex[bIdx];
                SceneNode childNode = boneNodeByIndex[bIdx];

                if (childNode.ParentId.HasValue)
                {
                    continue;
                }

                bool isSelfParent = !string.IsNullOrWhiteSpace(bone.Parent) &&
                                    !string.IsNullOrWhiteSpace(bone.Name) &&
                                    string.Equals(bone.Parent, bone.Name, StringComparison.Ordinal);

                if (!isSelfParent &&
                    !string.IsNullOrWhiteSpace(bone.Parent) &&
                    bedrockBoneByName.TryGetValue(bone.Parent, out var parentEntry) &&
                    parentEntry.Index != bIdx)
                {
                    BoneData parentBoneData = boneDataByIndex[parentEntry.Index];
                    SceneNode parentNode = boneNodeByIndex[parentEntry.Index];

                    if (scene.Graph.AddNode(parentNode, childNode))
                    {
                        childBoneData.ParentBoneId = parentBoneData.Id;
                        if (!parentBoneData.ChildBoneIds.Contains(childBoneData.Id))
                        {
                            parentBoneData.ChildBoneIds.Add(childBoneData.Id);
                        }
                    }
                    else
                    {
                        // Cycle or unadded parent fallback: attach directly under geoRootNode with root-relative pivot
                        childNode.LocalTransform.Position = boneUsmPivots[bIdx];
                        childBoneData.LocalTransform.Position = boneUsmPivots[bIdx];
                        scene.Graph.AddNode(geoRootNode, childNode);
                        skeleton.RootBoneId ??= childBoneData.Id;
                        boneIsAttachedAsRoot[bIdx] = true;

                        warnings.Add(new WarningRecord
                        {
                            Code = JsonFormatErrorCodes.BrokenReferenceOrHierarchy,
                            Message = $"Bone '{childBoneData.Name}' (index {bIdx}) could not attach to parent '{bone.Parent}' (cycle or hierarchy conflict); attached as root bone.",
                            SourceComponent = $"{geoId}.bones[{bIdx}].parent"
                        });
                    }
                }
                else
                {
                    skeleton.RootBoneId ??= childBoneData.Id;
                    scene.Graph.AddNode(geoRootNode, childNode);
                    boneIsAttachedAsRoot[bIdx] = true;
                }
            }

            attachedAsRootPerGeo.Add(boneIsAttachedAsRoot);
            scene.Skeletons.Add(skeleton);
        }

        // Preserve sanitized Bedrock Geometry document snapshot in ExtensionData
        AttachDocumentExtensionData(scene, document, attachedAsRootPerGeo, options.PreserveRawData);

        lossReport.RecordSupported("BedrockGeometry", $"Converted {document.Geometries.Count} Bedrock geometry definition(s), {totalBones} bone(s) ({bonesWithParent} with parent), {totalCubes} cube(s) ({validCubes} valid, {errorCubes} invalid, {cubesWithUv} with UV), and {totalLocators} locator(s).");
        lossReport.RecordSupported("BedrockGeometryDiagnostics", $"Diagnostics: {document.Geometries.Count} geometries, {totalBones} bones, {totalCubes} cubes, {generatedMeshes} meshes, {totalFaces} faces, {totalVertices} vertices, {totalTriangles} triangles.");
        if (preservedExtensions > 0 && options.PreserveRawData)
        {
            lossReport.RecordPreservedRaw("BedrockExtensions", $"Preserved {preservedExtensions} unknown/custom JSON properties in USM ExtensionData.");
        }

        var diagExt = new ExtensionData("bedrock:diagnostics");
        diagExt.Values["totalGeometries"] = JsonSerializer.SerializeToElement(document.Geometries.Count);
        diagExt.Values["totalBones"] = JsonSerializer.SerializeToElement(totalBones);
        diagExt.Values["totalCubes"] = JsonSerializer.SerializeToElement(totalCubes);
        diagExt.Values["sourceCubeCount"] = JsonSerializer.SerializeToElement(totalCubes);
        diagExt.Values["validCubes"] = JsonSerializer.SerializeToElement(validCubes);
        diagExt.Values["errorCubes"] = JsonSerializer.SerializeToElement(errorCubes);
        diagExt.Values["invalidCubeCount"] = JsonSerializer.SerializeToElement(errorCubes);
        diagExt.Values["meshes"] = JsonSerializer.SerializeToElement(generatedMeshes);
        diagExt.Values["generatedMeshCount"] = JsonSerializer.SerializeToElement(generatedMeshes);
        diagExt.Values["warningCount"] = JsonSerializer.SerializeToElement(warnings.Count);
        diagExt.Values["faces"] = JsonSerializer.SerializeToElement(totalFaces);
        diagExt.Values["vertices"] = JsonSerializer.SerializeToElement(totalVertices);
        diagExt.Values["triangles"] = JsonSerializer.SerializeToElement(totalTriangles);
        diagExt.Values["cubesWithUv"] = JsonSerializer.SerializeToElement(cubesWithUv);
        diagExt.Values["bonesWithParent"] = JsonSerializer.SerializeToElement(bonesWithParent);
        scene.Metadata.AddExtension(diagExt);

        scene.Metadata.LossReport = lossReport;
        scene.Metadata.Warnings.AddRange(warnings);

        var report = new BedrockConversionReport
        {
            FormatVersion = document.FormatVersion,
            SchemaFamily = document.SchemaFamily,
            GeometryCount = document.Geometries.Count,
            BoneCount = totalBones,
            CubeCount = totalCubes,
            LocatorCount = totalLocators,
            PolyMeshCount = totalPolyMeshes,
            GeneratedMeshCount = generatedMeshes,
            PreservedExtensionCount = preservedExtensions,
            ValidCubeCount = validCubes,
            ErrorCubeCount = errorCubes,
            MeshCount = generatedMeshes,
            FaceCount = totalFaces,
            VertexCount = totalVertices,
            TriangleCount = totalTriangles,
            CubesWithUvCount = cubesWithUv,
            BonesWithParentCount = bonesWithParent,
            LossReport = lossReport,
            Warnings = warnings,
            Issues = issues
        };

        if (options.SourceFileName is { } source && source.EndsWith(".geo.json", StringComparison.OrdinalIgnoreCase))
        {
            string skin = source[..^".geo.json".Length] + ".png";
            if (File.Exists(skin))
            {
                foreach (var material in scene.Materials.Materials)
                    material.CustomProperties["diffuseTexture"] = JsonSerializer.SerializeToElement(Path.GetFullPath(skin));
            }
        }

        return (scene, report);
    }

    private static void AttachDocumentExtensionData(
        Scene3D scene,
        BedrockGeometryDocument document,
        IReadOnlyList<bool[]> attachedAsRootPerGeo,
        bool preserveRawData)
    {
        BedrockGeometryDocument sanitizedDocument = BuildSanitizedSnapshotDocument(document, attachedAsRootPerGeo, preserveRawData);
        if (sanitizedDocument.Geometries.Count == 0)
        {
            return;
        }

        var exporter = new BedrockGeometryExporter();
        string canonicalJson = exporter.ExportToString(sanitizedDocument, new BedrockGeometryWriteOptions
        {
            PrettyPrint = false,
            PreserveOrder = true,
            PreserveMetadata = true,
            WriteExtensionData = preserveRawData,
            VerifyAfterWrite = false
        });

        using JsonDocument jsonDoc = JsonDocument.Parse(canonicalJson);
        var ext = new ExtensionData(ExtensionNamespace);
        ext.Values["formatVersion"] = JsonSerializer.SerializeToElement(sanitizedDocument.FormatVersion);
        ext.Values["schemaFamily"] = JsonSerializer.SerializeToElement(sanitizedDocument.SchemaFamily.ToString());
        ext.Values["documentSnapshot"] = jsonDoc.RootElement.Clone();
        scene.Metadata.AddExtension(ext);
    }

    private static BedrockGeometryDocument BuildSanitizedSnapshotDocument(
        BedrockGeometryDocument source,
        IReadOnlyList<bool[]> attachedAsRootPerGeo,
        bool preserveRawData)
    {
        string formatVersion = !string.IsNullOrWhiteSpace(source.FormatVersion) ? source.FormatVersion : "1.12.0";
        BedrockGeometrySchemaFamily schemaFamily = source.SchemaFamily != BedrockGeometrySchemaFamily.Unknown
            ? source.SchemaFamily
            : BedrockGeometrySchemaFamily.Intermediate1120;

        var sanitized = new BedrockGeometryDocument
        {
            FormatVersion = formatVersion,
            SchemaFamily = schemaFamily,
            RootExtensionData = preserveRawData ? source.RootExtensionData.DeepClone() : new JsonExtensionData()
        };

        for (int gIdx = 0; gIdx < source.Geometries.Count; gIdx++)
        {
            Models.BedrockGeometry srcGeo = source.Geometries[gIdx];
            bool[]? attachedAsRoot = gIdx < attachedAsRootPerGeo.Count ? attachedAsRootPerGeo[gIdx] : null;

            var desc = new BedrockGeometryDescription
            {
                Identifier = !string.IsNullOrWhiteSpace(srcGeo.Description.Identifier)
                    ? srcGeo.Description.Identifier
                    : $"geometry.model_{gIdx}",
                TextureWidth = srcGeo.Description.TextureWidth > 0 ? srcGeo.Description.TextureWidth : 64,
                TextureHeight = srcGeo.Description.TextureHeight > 0 ? srcGeo.Description.TextureHeight : 64,
                VisibleBoundsWidth = srcGeo.Description.VisibleBoundsWidth is double vbw && double.IsFinite(vbw) && vbw >= 0.0 ? vbw : null,
                VisibleBoundsHeight = srcGeo.Description.VisibleBoundsHeight is double vbh && double.IsFinite(vbh) && vbh >= 0.0 ? vbh : null,
                VisibleBoundsOffset = srcGeo.Description.VisibleBoundsOffset is Vector3D vbo && vbo.IsFinite() ? vbo : null,
                ExtensionData = preserveRawData ? srcGeo.Description.ExtensionData.DeepClone() : new JsonExtensionData()
            };

            var sanitizedGeo = new Models.BedrockGeometry
            {
                Description = desc,
                ParentGeometryIdentifier = srcGeo.ParentGeometryIdentifier,
                Cape = srcGeo.Cape,
                ExtensionData = preserveRawData ? srcGeo.ExtensionData.DeepClone() : new JsonExtensionData()
            };

            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var resolvedNames = new string[srcGeo.Bones.Count];
            for (int bIdx = 0; bIdx < srcGeo.Bones.Count; bIdx++)
            {
                string candidate = !string.IsNullOrWhiteSpace(srcGeo.Bones[bIdx].Name)
                    ? srcGeo.Bones[bIdx].Name
                    : $"bone_{bIdx}";

                if (!seenNames.Add(candidate))
                {
                    int suffix = bIdx;
                    string unique = $"{candidate}__dup_{suffix}";
                    while (!seenNames.Add(unique))
                    {
                        suffix++;
                        unique = $"{candidate}__dup_{suffix}";
                    }
                    candidate = unique;
                }

                resolvedNames[bIdx] = candidate;
            }

            var validBoneNameSet = new HashSet<string>(resolvedNames, StringComparer.Ordinal);

            for (int bIdx = 0; bIdx < srcGeo.Bones.Count; bIdx++)
            {
                BedrockBone srcBone = srcGeo.Bones[bIdx];
                string resolvedName = resolvedNames[bIdx];
                bool forceRoot = attachedAsRoot is not null && bIdx < attachedAsRoot.Length && attachedAsRoot[bIdx];

                string? parentName = null;
                if (!forceRoot &&
                    !string.IsNullOrWhiteSpace(srcBone.Parent) &&
                    !string.Equals(srcBone.Parent, resolvedName, StringComparison.Ordinal) &&
                    validBoneNameSet.Contains(srcBone.Parent))
                {
                    parentName = srcBone.Parent;
                }

                var sanitizedBone = new BedrockBone
                {
                    Name = resolvedName,
                    Parent = parentName,
                    Pivot = srcBone.Pivot.IsFinite() ? srcBone.Pivot : Vector3D.Zero,
                    Rotation = srcBone.Rotation.IsFinite() ? srcBone.Rotation : Vector3D.Zero,
                    HasExplicitRotation = srcBone.HasExplicitRotation,
                    BindPoseRotation = srcBone.BindPoseRotation is Vector3D bpr && bpr.IsFinite() ? bpr : null,
                    Mirror = srcBone.Mirror,
                    Inflate = srcBone.Inflate is double bInf && double.IsFinite(bInf) ? bInf : null,
                    Debug = srcBone.Debug,
                    RenderGroupId = srcBone.RenderGroupId,
                    Binding = srcBone.Binding,
                    Material = srcBone.Material,
                    NeverRender = srcBone.NeverRender,
                    Reset = srcBone.Reset,
                    ExtensionData = preserveRawData ? srcBone.ExtensionData.DeepClone() : new JsonExtensionData()
                };

                foreach (BedrockCube srcCube in srcBone.Cubes)
                {
                    if (!srcCube.IsValidForConversion(srcBone))
                    {
                        continue;
                    }

                    var clonedCube = srcCube.DeepClone();
                    if (!preserveRawData)
                    {
                        clonedCube.ExtensionData = new JsonExtensionData();
                    }
                    sanitizedBone.Cubes.Add(clonedCube);
                }

                foreach ((string locKey, BedrockLocator locVal) in srcBone.Locators)
                {
                    if (!locVal.HasValidCoordinates)
                    {
                        continue;
                    }
                    sanitizedBone.Locators[locKey] = locVal.DeepClone();
                }

                if (srcBone.PolyMesh is { } srcPoly &&
                    srcPoly.Positions.Count > 0 &&
                    srcPoly.Positions.All(p => p.IsFinite()) &&
                    srcPoly.Normals.All(n => n.IsFinite()) &&
                    srcPoly.Uvs.All(uv => uv.IsFinite()))
                {
                    sanitizedBone.PolyMesh = srcPoly.DeepClone();
                }

                sanitizedGeo.Bones.Add(sanitizedBone);
            }

            sanitized.Geometries.Add(sanitizedGeo);
        }

        return sanitized;
    }

    private static MaterialData GetOrCreateMaterial(
        Scene3D scene,
        Dictionary<string, MaterialData> cache,
        string name)
    {
        if (cache.TryGetValue(name, out MaterialData? existing))
        {
            return existing;
        }

        var mat = new MaterialData(name);
        scene.Materials.Add(mat);
        cache[name] = mat;
        return mat;
    }

    private static MeshData? BuildPolyMesh(
        BedrockPolyMesh polyMesh,
        string meshName,
        Guid materialId,
        Vector3D safeBonePivot,
        string boneName,
        string boneSourceComponent,
        List<WarningRecord> warnings)
    {
        if (polyMesh.Positions.Count == 0)
        {
            return null;
        }

        Vector3D usmBonePivot = BedrockCoordinateConverter.BedrockPositionToUsm(safeBonePivot);
        var mesh = new MeshData(meshName, MeshTopology.Polygons);
        bool warnedInvalidPos = false;
        bool warnedInvalidAttr = false;

        if (polyMesh.Polys.Count > 0)
        {
            foreach (int[][] face in polyMesh.Polys)
            {
                if (face.Length < 3)
                {
                    continue;
                }

                var faceVertices = new List<Vertex>(face.Length);
                bool faceValid = true;

                foreach (int[] vertIndices in face)
                {
                    if (vertIndices.Length == 0)
                    {
                        faceValid = false;
                        break;
                    }

                    int posIdx = vertIndices[0];
                    if (posIdx < 0 || posIdx >= polyMesh.Positions.Count)
                    {
                        faceValid = false;
                        break;
                    }

                    Vector3D rawPos = polyMesh.Positions[posIdx];
                    if (!rawPos.IsFinite())
                    {
                        faceValid = false;
                        if (!warnedInvalidPos)
                        {
                            warnedInvalidPos = true;
                            warnings.Add(new WarningRecord
                            {
                                Code = "BEDROCK_INVALID_POLYMESH",
                                Message = $"PolyMesh on bone '{boneName}' contains non-finite position(s); invalid polygon faces were skipped.",
                                SourceComponent = $"{boneSourceComponent}.poly_mesh"
                            });
                        }
                        break;
                    }

                    Vector3D pos = BedrockCoordinateConverter.BedrockPositionToUsm(rawPos) - usmBonePivot;

                    Vector3D? norm = null;
                    if (vertIndices.Length >= 2 && vertIndices[1] >= 0 && vertIndices[1] < polyMesh.Normals.Count)
                    {
                        Vector3D rawNorm = polyMesh.Normals[vertIndices[1]];
                        if (rawNorm.IsFinite() && rawNorm.LengthSquared() > 1e-12)
                        {
                            norm = BedrockCoordinateConverter.BedrockDirectionToUsm(rawNorm).Normalize();
                        }
                        else if (!warnedInvalidAttr)
                        {
                            warnedInvalidAttr = true;
                            warnings.Add(new WarningRecord
                            {
                                Code = "BEDROCK_INVALID_POLYMESH",
                                Message = $"PolyMesh on bone '{boneName}' contains non-finite or zero-length normal(s); invalid normals were omitted.",
                                SourceComponent = $"{boneSourceComponent}.poly_mesh.normals"
                            });
                        }
                    }

                    Vector2D? uv = null;
                    if (vertIndices.Length >= 3 && vertIndices[2] >= 0 && vertIndices[2] < polyMesh.Uvs.Count)
                    {
                        Vector2D rawUv = polyMesh.Uvs[vertIndices[2]];
                        if (rawUv.IsFinite())
                        {
                            uv = rawUv;
                        }
                        else if (!warnedInvalidAttr)
                        {
                            warnedInvalidAttr = true;
                            warnings.Add(new WarningRecord
                            {
                                Code = "BEDROCK_INVALID_POLYMESH",
                                Message = $"PolyMesh on bone '{boneName}' contains non-finite UV(s); invalid UVs were omitted.",
                                SourceComponent = $"{boneSourceComponent}.poly_mesh.uvs"
                            });
                        }
                    }

                    faceVertices.Add(new Vertex(pos, norm, uv));
                }

                if (faceValid && faceVertices.Count >= 3)
                {
                    var faceIndices = new List<int>(faceVertices.Count);
                    foreach (Vertex v in faceVertices)
                    {
                        faceIndices.Add(mesh.Vertices.Count);
                        mesh.Vertices.Add(v);
                    }
                    mesh.Faces.Add(new Face(faceIndices, materialId));
                }
            }
        }
        else
        {
            for (int i = 0; i + 2 < polyMesh.Positions.Count; i += 3)
            {
                Vector3D p0 = polyMesh.Positions[i];
                Vector3D p1 = polyMesh.Positions[i + 1];
                Vector3D p2 = polyMesh.Positions[i + 2];
                if (!p0.IsFinite() || !p1.IsFinite() || !p2.IsFinite())
                {
                    if (!warnedInvalidPos)
                    {
                        warnedInvalidPos = true;
                        warnings.Add(new WarningRecord
                        {
                            Code = "BEDROCK_INVALID_POLYMESH",
                            Message = $"PolyMesh on bone '{boneName}' contains non-finite position(s); invalid triangles were skipped.",
                            SourceComponent = $"{boneSourceComponent}.poly_mesh"
                        });
                    }
                    continue;
                }

                int baseIdx = mesh.Vertices.Count;
                for (int k = 0; k < 3; k++)
                {
                    int idx = i + k;
                    Vector3D pos = BedrockCoordinateConverter.BedrockPositionToUsm(polyMesh.Positions[idx]) - usmBonePivot;
                    Vector3D? norm = null;
                    if (idx < polyMesh.Normals.Count)
                    {
                        Vector3D rawNorm = polyMesh.Normals[idx];
                        if (rawNorm.IsFinite() && rawNorm.LengthSquared() > 1e-12)
                        {
                            norm = BedrockCoordinateConverter.BedrockDirectionToUsm(rawNorm).Normalize();
                        }
                        else if (!warnedInvalidAttr)
                        {
                            warnedInvalidAttr = true;
                            warnings.Add(new WarningRecord
                            {
                                Code = "BEDROCK_INVALID_POLYMESH",
                                Message = $"PolyMesh on bone '{boneName}' contains non-finite or zero-length normal(s); invalid normals were omitted.",
                                SourceComponent = $"{boneSourceComponent}.poly_mesh.normals"
                            });
                        }
                    }
                    Vector2D? uv = idx < polyMesh.Uvs.Count && polyMesh.Uvs[idx].IsFinite()
                        ? polyMesh.Uvs[idx]
                        : null;
                    mesh.Vertices.Add(new Vertex(pos, norm, uv));
                }

                mesh.Faces.Add(new Face([baseIdx, baseIdx + 1, baseIdx + 2], materialId));
            }
        }

        return mesh.Vertices.Count > 0 && mesh.Faces.Count > 0 ? mesh : null;
    }
}

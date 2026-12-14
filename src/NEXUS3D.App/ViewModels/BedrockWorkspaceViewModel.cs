using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Skeletons;
using NEXUS3D.Formats.BedrockGeometry.Conversion;
using NEXUS3D.Formats.BedrockGeometry.Models;
using NEXUS3D.Formats.BedrockGeometry.Parsing;

namespace NEXUS3D.App.ViewModels;

/// <summary>
/// Observable item representing an individual Bedrock cuboid in the hierarchy and inspector.
/// Supports interactive editing of Origin, Size, Pivot, Rotation, Inflate, UV, Mirror, and bind-pose reset.
/// </summary>
public sealed partial class BedrockCubeItemViewModel : ObservableObject
{
    private bool _isUpdating;

    public Guid? NodeId { get; init; }
    public string CubeId { get; init; } = string.Empty;
    public required string Name { get; init; }
    public string GeometryId { get; init; } = string.Empty;
    public string BoneId { get; init; } = string.Empty;
    public string BoneName { get; init; } = string.Empty;
    public string? ParentBone { get; init; }

    [ObservableProperty]
    private string _origin = string.Empty;

    [ObservableProperty]
    private string _size = string.Empty;

    [ObservableProperty]
    private string _pivot = string.Empty;

    [ObservableProperty]
    private string _rotation = string.Empty;

    [ObservableProperty]
    private string _uv = string.Empty;

    [ObservableProperty]
    private bool _mirror;

    [ObservableProperty]
    private float _inflate;

    [ObservableProperty]
    private string _material = "default";

    [ObservableProperty]
    private bool _isSelected;

    // Original bind-pose cube values for ResetTransform
    public string OriginalOrigin { get; set; } = string.Empty;
    public string OriginalSize { get; set; } = string.Empty;
    public string OriginalPivot { get; set; } = string.Empty;
    public string OriginalRotation { get; set; } = string.Empty;
    public string OriginalUv { get; set; } = string.Empty;
    public float OriginalInflate { get; set; }
    public bool OriginalMirror { get; set; }

    public BedrockCube? SourceCube { get; set; }
    public BedrockBone? SourceBone { get; set; }
    public BedrockGeometryDescription? SourceDescription { get; set; }
    public Guid? MaterialId { get; set; }

    internal BedrockWorkspaceViewModel? Workspace { get; set; }

    partial void OnOriginChanged(string value) => OnPropertyEdited();
    partial void OnSizeChanged(string value) => OnPropertyEdited();
    partial void OnPivotChanged(string value) => OnPropertyEdited();
    partial void OnRotationChanged(string value) => OnPropertyEdited();
    partial void OnUvChanged(string value) => OnPropertyEdited();
    partial void OnInflateChanged(float value) => OnPropertyEdited();
    partial void OnMirrorChanged(bool value) => OnPropertyEdited();

    private void OnPropertyEdited()
    {
        if (_isUpdating) return;
        Workspace?.RecalculateCubeMesh(this);
    }

    /// <summary>
    /// Restores original bind-pose cube values and triggers immediate mesh recalculation and Viewport refresh.
    /// </summary>
    [RelayCommand]
    public void ResetTransform()
    {
        _isUpdating = true;
        try
        {
            Origin = OriginalOrigin;
            Size = OriginalSize;
            Pivot = OriginalPivot;
            Rotation = OriginalRotation;
            Uv = OriginalUv;
            Inflate = OriginalInflate;
            Mirror = OriginalMirror;
        }
        finally
        {
            _isUpdating = false;
        }

        Workspace?.RecalculateCubeMesh(this);
    }
}

/// <summary>
/// Observable node representing a Bedrock bone in the skeleton hierarchy with child bones and cuboids.
/// </summary>
public sealed partial class BedrockBoneNodeViewModel : ObservableObject
{
    public Guid? NodeId { get; init; }
    public required string Name { get; init; }
    public string? ParentName { get; init; }
    public required string Pivot { get; init; }
    public required string Rotation { get; init; }
    private SceneNode? _joint;
    private Vector3D _original;
    private Action? _refresh;
    [ObservableProperty] private double _angleX;
    [ObservableProperty] private double _angleY;
    [ObservableProperty] private double _angleZ;

    public void BindJoint(SceneNode? node, Vector3D original, Action refresh)
    {
        _joint = null;
        _original = original;
        var angles = original;
        if (node?.Object?.Properties.TryGetValue("editor.pose", out var saved) == true)
            angles = new Vector3D(saved[0].GetDouble(), saved[1].GetDouble(), saved[2].GetDouble());
        AngleX = angles.X;
        AngleY = angles.Y;
        AngleZ = angles.Z;
        _joint = node;
        _refresh = refresh;
    }

    partial void OnAngleXChanged(double value) => UpdateJoint();
    partial void OnAngleYChanged(double value) => UpdateJoint();
    partial void OnAngleZChanged(double value) => UpdateJoint();

    private void UpdateJoint()
    {
        var angles = new Vector3D(AngleX, AngleY, AngleZ);
        if (_joint?.Object is not { } obj || !angles.IsFinite()) return;
        _joint.LocalTransform.Rotation = BedrockCoordinateConverter.BedrockRotationToUsmQuaternion(angles);
        obj.Properties["editor.pose"] = JsonSerializer.SerializeToElement(new[] { AngleX, AngleY, AngleZ });
        _refresh?.Invoke();
    }

    [RelayCommand]
    private void ResetJoint()
    {
        AngleX = _original.X;
        AngleY = _original.Y;
        AngleZ = _original.Z;
    }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded = true;

    public ObservableCollection<BedrockBoneNodeViewModel> Children { get; } = [];
    public ObservableCollection<BedrockCubeItemViewModel> Cubes { get; } = [];

    public IEnumerable<object> OutlinerChildren => Children.Cast<object>().Concat(Cubes.Cast<object>());

    public int TotalBoneCount => 1 + Children.Sum(c => c.TotalBoneCount);
    public int TotalCubeCount => Cubes.Count + Children.Sum(c => c.TotalCubeCount);
}

/// <summary>
/// Observable node representing a Bedrock geometry definition (e.g. geometry.nexus_guardian).
/// </summary>
public sealed partial class BedrockGeometryNodeViewModel : ObservableObject
{
    public required string Identifier { get; init; }
    public string FormatVersion { get; init; } = "1.12.0";

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded = true;

    public ObservableCollection<BedrockBoneNodeViewModel> Bones { get; } = [];
    public ObservableCollection<BedrockBoneNodeViewModel> Children => Bones;

    public int TotalBoneCount => Bones.Sum(b => b.TotalBoneCount);
    public int TotalCubeCount => Bones.Sum(b => b.TotalCubeCount);
}

/// <summary>
/// Specialized ViewModel managing Bedrock Geometry (.geo.json) Bone Hierarchy, Cube Inspection, Kinematics,
/// Geometry Diagnostics, and Interactive Cube Property Editing.
/// Builds an observable tree structure: Geometry -> Bone -> Cubes with bidirectional selection synchronization
/// between the 3D Viewport and Object Inspector.
/// </summary>
public sealed partial class BedrockWorkspaceViewModel : ObservableObject
{
    private ObjectInspectorViewModel? _inspector;
    private Scene3D? _currentScene;

    [ObservableProperty]
    private int _boneCount;

    [ObservableProperty]
    private int _cubeCount;

    // Full 14 Geometry Diagnostics
    [ObservableProperty]
    private int _totalGeometries;

    [ObservableProperty]
    private int _totalBones;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceCubeCount))]
    private int _totalCubes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidCubeCount))]
    private int _validCubes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InvalidCubeCount))]
    private int _errorCubes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneratedMeshCount))]
    private int _meshes;

    [ObservableProperty]
    private bool _hasInvalidCubeWarning;

    [ObservableProperty]
    private string _invalidCubeWarningMessage = string.Empty;

    public ObservableCollection<string> InvalidCubeWarnings { get; } = [];

    public int SourceCubeCount => TotalCubes;
    public int ValidCubeCount => ValidCubes;
    public int InvalidCubeCount => ErrorCubes;
    public int GeneratedMeshCount => Meshes;

    [ObservableProperty]
    private int _faces;

    [ObservableProperty]
    private int _vertices;

    [ObservableProperty]
    private int _triangles;

    [ObservableProperty]
    private int _cubesWithUv;

    [ObservableProperty]
    private int _cubesMissingUv;

    [ObservableProperty]
    private int _bonesWithParent;

    [ObservableProperty]
    private int _texturesFound;

    [ObservableProperty]
    private int _missingTextures;

    [ObservableProperty]
    private bool _hasMissingTextureWarning;

    [ObservableProperty]
    private string _missingTextureWarningMessage = "Missing Texture: Không tìm thấy ảnh Skin tương ứng với Geometry.";

    [ObservableProperty]
    private BedrockGeometryNodeViewModel? _selectedGeometry;

    [ObservableProperty]
    private BedrockBoneNodeViewModel? _selectedBone;

    [ObservableProperty]
    private BedrockCubeItemViewModel? _selectedCube;

    [ObservableProperty]
    private bool _showPivotGizmos = true;

    [ObservableProperty]
    private bool _showBoneConnections = true;

    [ObservableProperty]
    private bool _showUvOverlay;

    public ObservableCollection<BedrockGeometryNodeViewModel> Geometries { get; } = [];
    public ObservableCollection<BedrockBoneNodeViewModel> RootBones { get; } = [];

    /// <summary>
    /// Event raised when an individual cube is selected, passing its SceneNode ID string to notify Viewport.
    /// </summary>
    public event EventHandler<string?>? CubeHighlightRequested;

    /// <summary>
    /// Event raised when an individual cube is selected, passing its SceneNode ID string to notify Viewport.
    /// </summary>
    public event EventHandler<string?>? CubeSelected;

    /// <summary>
    /// Event raised when the selected cube item changes.
    /// </summary>
    public event EventHandler<BedrockCubeItemViewModel?>? CubeSelectionChanged;

    /// <summary>
    /// Event raised when a cube's mesh vertices are recalculated after editing or resetting properties.
    /// </summary>
    public event EventHandler<BedrockCubeItemViewModel?>? CubeMeshUpdated;

    /// <summary>
    /// Delegate to notify the 3D Viewport to refresh immediately when geometry or properties change.
    /// </summary>
    public Action? ViewportRefresher { get; set; }

    /// <summary>
    /// Optional direct delegate to trigger node selection in the active 3D Viewport.
    /// </summary>
    public Action<string?>? ViewportNodeSelector { get; set; }

    public ObjectInspectorViewModel? Inspector
    {
        get => _inspector;
        set => _inspector = value;
    }

    public BedrockWorkspaceViewModel() : this(null)
    {
    }

    public BedrockWorkspaceViewModel(ObjectInspectorViewModel? inspector = null)
    {
        _inspector = inspector;
    }

    /// <summary>
    /// Loads and builds the observable Geometry -> Bone -> Cubes hierarchy and Diagnostics from a Universal Scene Model (<see cref="Scene3D"/>).
    /// </summary>
    public void LoadFromScene(Scene3D scene) => LoadFromScene(scene, null);

    /// <summary>
    /// Loads and builds the observable Geometry -> Bone -> Cubes hierarchy and Diagnostics from a Universal Scene Model (<see cref="Scene3D"/>) and source file path.
    /// </summary>
    public void LoadFromScene(Scene3D scene, string? filePath)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _currentScene = scene;

        Geometries.Clear();
        RootBones.Clear();
        SelectedGeometry = null;
        SelectedBone = null;
        SelectedCube = null;

        int totalBones = 0;
        int totalCubes = 0;
        int validCubes = 0;
        int errorCubes = 0;
        int cubesWithUv = 0;
        int bonesWithParent = 0;

        // Collect all SceneNodes by name and by deterministic (geometryIndex, boneOrderIndex)
        var sceneNodesByName = new Dictionary<string, SceneNode>(StringComparer.Ordinal);
        var sceneNodesByGeoBoneIndex = new Dictionary<(int GeometryIndex, int BoneOrderIndex), SceneNode>();
        foreach (var node in scene.Graph.Traverse())
        {
            var props = node.Object?.Properties;
            bool isCubeNode = props is not null &&
                              (props.ContainsKey("bedrock.cubeIndex") ||
                               props.ContainsKey("bedrock.validCubeIndex") ||
                               props.ContainsKey("CubeId") ||
                               props.ContainsKey("bedrock.cubeId"));
            if (!isCubeNode)
            {
                sceneNodesByName.TryAdd(node.Name, node);
                if (props is not null && TryGetIntProperty(props, "bedrock.boneOrderIndex", out int boneOrderIdx))
                {
                    int geoIdx = TryGetIntProperty(props, "bedrock.geometryIndex", out int gIdxProp) ? gIdxProp : 0;
                    sceneNodesByGeoBoneIndex.TryAdd((geoIdx, boneOrderIdx), node);
                }
            }
        }

        // 1. Try reading from preserved Bedrock JSON document snapshot
        BedrockGeometryDocument? document = null;
        if (scene.Metadata.Extensions.TryGetValue(BedrockGeometryToSceneConverter.ExtensionNamespace, out var ext) &&
            ext.Values.TryGetValue("documentSnapshot", out var snapElem))
        {
            try
            {
                var parser = new BedrockGeometryParser();
                var parseResult = parser.Parse(snapElem.GetRawText(), new BedrockGeometryReadOptions { StrictMode = false });
                document = parseResult.Document;
            }
            catch
            {
                document = null;
            }
        }

        if (document is not null && document.Geometries.Count > 0)
        {
            for (int gIdx = 0; gIdx < document.Geometries.Count; gIdx++)
            {
                var geo = document.Geometries[gIdx];
                string geoId = !string.IsNullOrWhiteSpace(geo.Description.Identifier)
                    ? geo.Description.Identifier
                    : $"geometry.model_{gIdx}";

                var geoVm = new BedrockGeometryNodeViewModel
                {
                    Identifier = geoId,
                    FormatVersion = document.FormatVersion
                };

                var boneVmList = new BedrockBoneNodeViewModel[geo.Bones.Count];
                var boneVmMap = new Dictionary<string, BedrockBoneNodeViewModel>(StringComparer.Ordinal);

                for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
                {
                    var bone = geo.Bones[bIdx];
                    totalBones++;
                    if (!string.IsNullOrEmpty(bone.Parent))
                    {
                        bonesWithParent++;
                    }

                    SceneNode? boneNode = null;
                    if (!sceneNodesByGeoBoneIndex.TryGetValue((gIdx, bIdx), out boneNode) &&
                        !string.IsNullOrWhiteSpace(bone.Name))
                    {
                        sceneNodesByName.TryGetValue(bone.Name, out boneNode);
                    }
                    if (boneNode is null)
                    {
                        sceneNodesByName.TryGetValue($"bone_{bIdx}", out boneNode);
                    }

                    string resolvedBoneName = !string.IsNullOrWhiteSpace(bone.Name)
                        ? bone.Name
                        : (boneNode?.Name ?? $"bone_{bIdx}");

                    Vector3D effectiveRot = bone.EffectiveRotation;

                    var boneVm = new BedrockBoneNodeViewModel
                    {
                        NodeId = boneNode?.Id,
                        Name = resolvedBoneName,
                        ParentName = bone.Parent,
                        Pivot = FormatVector3(bone.Pivot),
                        Rotation = FormatRotation3(effectiveRot)
                    };

                    boneVm.BindJoint(boneNode, effectiveRot, () => ViewportRefresher?.Invoke());
                    List<SceneNode> cubeChildNodes = boneNode is not null
                        ? boneNode.Children
                            .Where(c => c.Object?.Properties.ContainsKey("bedrock.cubeIndex") == true)
                            .ToList()
                        : [];
                    var claimedCubeNodeIds = new HashSet<Guid>();
                    int validCubeOrderIdx = 0;

                    for (int cIdx = 0; cIdx < bone.Cubes.Count; cIdx++)
                    {
                        totalCubes++;
                        var cube = bone.Cubes[cIdx];

                        if (cube.Uv is not null)
                        {
                            cubesWithUv++;
                        }

                        if (!cube.IsValidForConversion(bone))
                        {
                            errorCubes++;
                            continue;
                        }

                        validCubes++;

                        string cubeName = $"{resolvedBoneName}_cube_{cIdx}";
                        if (cube.ExtensionData.TryGet("name", out var extNameElem) &&
                            extNameElem.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(extNameElem.GetString()))
                        {
                            cubeName = extNameElem.GetString()!;
                        }

                        // Match valid cube strictly against unclaimed cube-only child nodes
                        SceneNode? cubeNode = null;
                        if (cubeChildNodes.Count > 0)
                        {
                            cubeNode =
                                cubeChildNodes.FirstOrDefault(c =>
                                    !claimedCubeNodeIds.Contains(c.Id) &&
                                    TryGetIntProperty(c.Object?.Properties, "bedrock.validCubeIndex", out int vIdx) &&
                                    vIdx == validCubeOrderIdx)
                                ?? cubeChildNodes.FirstOrDefault(c =>
                                    !claimedCubeNodeIds.Contains(c.Id) &&
                                    TryGetIntProperty(c.Object?.Properties, "bedrock.cubeIndex", out int srcIdx) &&
                                    srcIdx == cIdx)
                                ?? cubeChildNodes.FirstOrDefault(c =>
                                    !claimedCubeNodeIds.Contains(c.Id) &&
                                    string.Equals(c.Name, cubeName, StringComparison.Ordinal))
                                ?? cubeChildNodes.FirstOrDefault(c =>
                                    !claimedCubeNodeIds.Contains(c.Id));

                            if (cubeNode is not null)
                            {
                                claimedCubeNodeIds.Add(cubeNode.Id);
                            }
                        }

                        validCubeOrderIdx++;
                        string displayCubeName = cubeNode?.Name ?? cubeName;

                        var cubePivot = cube.Pivot ?? bone.Pivot;
                        var cubeRot = cube.Rotation ?? Vector3D.Zero;
                        double inflate = cube.Inflate ?? bone.Inflate ?? 0.0;
                        bool mirror = cube.Mirror ?? bone.Mirror ?? false;
                        string uv = cube.Uv?.Mode == BedrockUvMode.BoxUv
                            ? FormatVector2(cube.Uv.BoxUvOffset)
                            : (cube.Uv?.Mode == BedrockUvMode.PerFaceUv ? "PerFace" : "0, 0");

                        string origStr = FormatVector3(cube.Origin);
                        string sizeStr = FormatVector3(cube.Size);
                        string pivStr = FormatVector3(cubePivot);
                        string rotStr = FormatRotation3(cubeRot);

                        var cubeVm = new BedrockCubeItemViewModel
                        {
                            NodeId = cubeNode?.Id,
                            CubeId = cubeNode?.Id.ToString() ?? Guid.NewGuid().ToString(),
                            Name = displayCubeName,
                            GeometryId = geoId,
                            BoneId = boneNode?.Id.ToString() ?? string.Empty,
                            BoneName = resolvedBoneName,
                            ParentBone = bone.Parent,
                            Origin = origStr,
                            Size = sizeStr,
                            Pivot = pivStr,
                            Rotation = rotStr,
                            Uv = uv,
                            Mirror = mirror,
                            Inflate = (float)inflate,
                            Material = bone.Material ?? "default"
                        };

                        cubeVm.OriginalOrigin = origStr;
                        cubeVm.OriginalSize = sizeStr;
                        cubeVm.OriginalPivot = pivStr;
                        cubeVm.OriginalRotation = rotStr;
                        cubeVm.OriginalUv = uv;
                        cubeVm.OriginalInflate = (float)inflate;
                        cubeVm.OriginalMirror = mirror;

                        cubeVm.SourceCube = cube;
                        cubeVm.SourceBone = bone;
                        cubeVm.SourceDescription = geo.Description;
                        cubeVm.MaterialId = cubeNode?.Object?.Meshes.FirstOrDefault()?.Faces.FirstOrDefault()?.MaterialId;
                        cubeVm.Workspace = this;

                        boneVm.Cubes.Add(cubeVm);
                    }

                    boneVmList[bIdx] = boneVm;
                    if (!string.IsNullOrWhiteSpace(bone.Name))
                    {
                        boneVmMap.TryAdd(bone.Name, boneVm);
                    }
                }

                // Wire bone hierarchy safely (preventing self-parent and cycle loops in UI tree)
                var parentMap = new Dictionary<BedrockBoneNodeViewModel, BedrockBoneNodeViewModel>(ReferenceEqualityComparer.Instance);
                for (int bIdx = 0; bIdx < geo.Bones.Count; bIdx++)
                {
                    var bone = geo.Bones[bIdx];
                    var boneVm = boneVmList[bIdx];
                    if (!string.IsNullOrWhiteSpace(bone.Parent) &&
                        !string.Equals(bone.Parent, bone.Name, StringComparison.Ordinal) &&
                        boneVmMap.TryGetValue(bone.Parent, out var parentVm) &&
                        !ReferenceEquals(parentVm, boneVm) &&
                        !CreatesBoneVmCycle(boneVm, parentVm, parentMap))
                    {
                        parentMap[boneVm] = parentVm;
                        parentVm.Children.Add(boneVm);
                    }
                    else
                    {
                        geoVm.Bones.Add(boneVm);
                        RootBones.Add(boneVm);
                    }
                }

                Geometries.Add(geoVm);
            }
        }
        else
        {
            // 2. Fallback for scenes without Bedrock snapshot (e.g. Skeletons or direct SceneNodes)
            var geoVm = new BedrockGeometryNodeViewModel
            {
                Identifier = string.IsNullOrWhiteSpace(scene.Name) ? "geometry.model" : scene.Name,
                FormatVersion = "1.12.0"
            };

            if (scene.Skeletons.Count > 0)
            {
                foreach (var skeleton in scene.Skeletons)
                {
                    var boneMap = new Dictionary<Guid, BedrockBoneNodeViewModel>();
                    foreach (var bone in skeleton.Bones)
                    {
                        totalBones++;
                        if (bone.ParentBoneId.HasValue) bonesWithParent++;

                        sceneNodesByName.TryGetValue(bone.Name, out var boneNode);

                        var vm = new BedrockBoneNodeViewModel
                        {
                            NodeId = boneNode?.Id,
                            Name = bone.Name,
                            Pivot = FormatVector3(bone.Pivot),
                            Rotation = FormatRotation3(bone.BindRotationDegrees)
                        };

                        if (boneNode is not null)
                        {
                            foreach (var childNode in boneNode.Children)
                            {
                                if (skeleton.Bones.Any(b => b.Name == childNode.Name)) continue;

                                totalCubes++;
                                validCubes++;
                                cubesWithUv++;
                                var props = childNode.Object?.Properties;
                                string orig = GetPropString(props, "Origin", "bedrock.origin") ?? "0, 0, 0";
                                string sz = GetPropString(props, "Size", "bedrock.size") ?? "1, 1, 1";
                                string piv = GetPropString(props, "Pivot", "bedrock.pivot") ?? vm.Pivot;
                                string rot = GetPropString(props, "Rotation", "bedrock.rotation") ?? "0°, 0°, 0°";
                                string uv = GetPropString(props, "UV", "bedrock.uv") ?? "0, 0";

                                var cubeVm = new BedrockCubeItemViewModel
                                {
                                    NodeId = childNode.Id,
                                    CubeId = childNode.Id.ToString(),
                                    Name = childNode.Name,
                                    GeometryId = geoVm.Identifier,
                                    BoneId = boneNode.Id.ToString(),
                                    BoneName = bone.Name,
                                    ParentBone = null,
                                    Origin = orig,
                                    Size = sz,
                                    Pivot = piv,
                                    Rotation = rot,
                                    Uv = uv,
                                    Mirror = false,
                                    Inflate = 0f,
                                    Material = "default"
                                };

                                cubeVm.OriginalOrigin = orig;
                                cubeVm.OriginalSize = sz;
                                cubeVm.OriginalPivot = piv;
                                cubeVm.OriginalRotation = rot;
                                cubeVm.OriginalUv = uv;
                                cubeVm.Workspace = this;

                                vm.Cubes.Add(cubeVm);
                            }
                        }

                        if (vm.Cubes.Count == 0)
                        {
                            foreach (var loc in bone.Locators)
                            {
                                totalCubes++;
                                validCubes++;
                                cubesWithUv++;
                                var rot = loc.RotationDegrees ?? Vector3D.Zero;
                                var cubeVm = new BedrockCubeItemViewModel
                                {
                                    CubeId = Guid.NewGuid().ToString(),
                                    Name = loc.Name,
                                    GeometryId = geoVm.Identifier,
                                    BoneId = string.Empty,
                                    BoneName = bone.Name,
                                    Origin = FormatVector3(loc.Offset),
                                    Size = "1, 1, 1",
                                    Pivot = FormatVector3(bone.Pivot),
                                    Rotation = FormatRotation3(rot),
                                    Uv = "0, 0",
                                    Mirror = false,
                                    Inflate = 0f,
                                    Material = "default"
                                };

                                cubeVm.OriginalOrigin = cubeVm.Origin;
                                cubeVm.OriginalSize = cubeVm.Size;
                                cubeVm.OriginalPivot = cubeVm.Pivot;
                                cubeVm.OriginalRotation = cubeVm.Rotation;
                                cubeVm.OriginalUv = cubeVm.Uv;
                                cubeVm.Workspace = this;

                                vm.Cubes.Add(cubeVm);
                            }
                        }

                        boneMap[bone.Id] = vm;
                    }

                    foreach (var bone in skeleton.Bones)
                    {
                        var vm = boneMap[bone.Id];
                        if (bone.ParentBoneId.HasValue && boneMap.TryGetValue(bone.ParentBoneId.Value, out var parentVm))
                        {
                            parentVm.Children.Add(vm);
                        }
                        else
                        {
                            geoVm.Bones.Add(vm);
                            RootBones.Add(vm);
                        }
                    }
                }
            }
            else
            {
                // Fallback for non-skeletal scene nodes
                foreach (var node in scene.Graph.Root.Children)
                {
                    totalBones++;
                    var p = node.LocalTransform.Position;
                    var bVm = new BedrockBoneNodeViewModel
                    {
                        NodeId = node.Id,
                        Name = node.Name,
                        Pivot = FormatVector3(p),
                        Rotation = "0°, 0°, 0°"
                    };

                    if (node.Object is { } obj)
                    {
                        foreach (var m in obj.Meshes)
                        {
                            totalCubes++;
                            validCubes++;
                            cubesWithUv++;
                            var min = m.Bounds.Min;
                            var max = m.Bounds.Max;
                            var size = max - min;
                            var cubeVm = new BedrockCubeItemViewModel
                            {
                                NodeId = node.Id,
                                CubeId = m.Id.ToString(),
                                Name = m.Name,
                                GeometryId = geoVm.Identifier,
                                BoneId = node.Id.ToString(),
                                BoneName = node.Name,
                                Origin = FormatVector3(min),
                                Size = FormatVector3(size),
                                Pivot = FormatVector3(p),
                                Rotation = "0°, 0°, 0°",
                                Uv = "0, 0",
                                Mirror = false,
                                Inflate = 0f,
                                Material = "default"
                            };

                            cubeVm.OriginalOrigin = cubeVm.Origin;
                            cubeVm.OriginalSize = cubeVm.Size;
                            cubeVm.OriginalPivot = cubeVm.Pivot;
                            cubeVm.OriginalRotation = cubeVm.Rotation;
                            cubeVm.OriginalUv = cubeVm.Uv;
                            cubeVm.Workspace = this;

                            bVm.Cubes.Add(cubeVm);
                        }
                    }

                    geoVm.Bones.Add(bVm);
                    RootBones.Add(bVm);
                }
            }

            Geometries.Add(geoVm);
        }

        // Expose full Geometry Diagnostics
        PopulateDiagnostics(scene, document, filePath, totalBones, totalCubes, validCubes, errorCubes, cubesWithUv, bonesWithParent);

        if (Geometries.Count > 0)
        {
            SelectedGeometry = Geometries[0];
        }

        if (RootBones.Count > 0)
        {
            SelectBone(RootBones[0]);
        }
    }

    private void PopulateDiagnostics(
        Scene3D scene,
        BedrockGeometryDocument? document,
        string? filePath,
        int totalBones,
        int totalCubes,
        int validCubes,
        int errorCubes,
        int cubesWithUv,
        int bonesWithParent)
    {
        TotalGeometries = 0;
        TotalBones = 0;
        TotalCubes = 0;
        ValidCubes = 0;
        ErrorCubes = 0;
        Meshes = 0;
        Faces = 0;
        Vertices = 0;
        Triangles = 0;
        CubesWithUv = 0;
        CubesMissingUv = 0;
        BonesWithParent = 0;
        TexturesFound = 0;
        MissingTextures = 0;
        HasMissingTextureWarning = false;
        MissingTextureWarningMessage = "Missing Texture: Không tìm thấy ảnh Skin tương ứng với Geometry.";
        HasInvalidCubeWarning = false;
        InvalidCubeWarningMessage = string.Empty;
        InvalidCubeWarnings.Clear();

        bool hasDiagExt = scene.Metadata.Extensions.TryGetValue("bedrock:diagnostics", out var diagExt) && diagExt is not null;
        if (hasDiagExt && diagExt != null)
        {
            if (diagExt.Values.TryGetValue("totalGeometries", out var tg) && tg.ValueKind == JsonValueKind.Number) TotalGeometries = tg.GetInt32();
            if (diagExt.Values.TryGetValue("totalBones", out var tb) && tb.ValueKind == JsonValueKind.Number) TotalBones = tb.GetInt32();
            if (diagExt.Values.TryGetValue("totalCubes", out var tc) && tc.ValueKind == JsonValueKind.Number) TotalCubes = tc.GetInt32();
            else if (diagExt.Values.TryGetValue("sourceCubeCount", out var sc) && sc.ValueKind == JsonValueKind.Number) TotalCubes = sc.GetInt32();
            if (diagExt.Values.TryGetValue("validCubes", out var vc) && vc.ValueKind == JsonValueKind.Number) ValidCubes = vc.GetInt32();
            if (diagExt.Values.TryGetValue("errorCubes", out var ec) && ec.ValueKind == JsonValueKind.Number) ErrorCubes = ec.GetInt32();
            else if (diagExt.Values.TryGetValue("invalidCubeCount", out var ic) && ic.ValueKind == JsonValueKind.Number) ErrorCubes = ic.GetInt32();
            if (diagExt.Values.TryGetValue("meshes", out var m) && m.ValueKind == JsonValueKind.Number) Meshes = m.GetInt32();
            else if (diagExt.Values.TryGetValue("generatedMeshCount", out var gm) && gm.ValueKind == JsonValueKind.Number) Meshes = gm.GetInt32();
            if (diagExt.Values.TryGetValue("faces", out var f) && f.ValueKind == JsonValueKind.Number) Faces = f.GetInt32();
            if (diagExt.Values.TryGetValue("vertices", out var v) && v.ValueKind == JsonValueKind.Number) Vertices = v.GetInt32();
            if (diagExt.Values.TryGetValue("triangles", out var tr) && tr.ValueKind == JsonValueKind.Number) Triangles = tr.GetInt32();
            if (diagExt.Values.TryGetValue("cubesWithUv", out var cuv) && cuv.ValueKind == JsonValueKind.Number) CubesWithUv = cuv.GetInt32();
            if (diagExt.Values.TryGetValue("bonesWithParent", out var bwp) && bwp.ValueKind == JsonValueKind.Number) BonesWithParent = bwp.GetInt32();
            if (diagExt.Values.TryGetValue("cubesMissingUv", out var cmuv) && cmuv.ValueKind == JsonValueKind.Number) CubesMissingUv = cmuv.GetInt32();
            else CubesMissingUv = Math.Max(0, TotalCubes - CubesWithUv);
            if (diagExt.Values.TryGetValue("texturesFound", out var tf) && tf.ValueKind == JsonValueKind.Number) TexturesFound = tf.GetInt32();
            if (diagExt.Values.TryGetValue("missingTextures", out var mt) && mt.ValueKind == JsonValueKind.Number) MissingTextures = mt.GetInt32();
            if (diagExt.Values.TryGetValue("hasMissingTextureWarning", out var hmtw) && (hmtw.ValueKind is JsonValueKind.True or JsonValueKind.False)) HasMissingTextureWarning = hmtw.GetBoolean();
            if (diagExt.Values.TryGetValue("missingTextureWarningMessage", out var mtwm) && mtwm.ValueKind == JsonValueKind.String) MissingTextureWarningMessage = mtwm.GetString() ?? MissingTextureWarningMessage;
        }
        else
        {
            var sceneMeshes = scene.Graph.Traverse()
                .Select(n => n.Object)
                .Where(obj => obj is not null)
                .SelectMany(obj => obj!.Meshes)
                .ToList();

            TotalGeometries = document?.Geometries.Count ?? Math.Max(1, Geometries.Count);
            TotalBones = totalBones;
            TotalCubes = totalCubes;
            ValidCubes = validCubes;
            ErrorCubes = errorCubes;
            Meshes = sceneMeshes.Count > 0 ? sceneMeshes.Count : validCubes;
            Faces = sceneMeshes.Sum(m => m.Faces.Count);
            Vertices = sceneMeshes.Sum(m => m.Vertices.Count);
            Triangles = sceneMeshes.Sum(m => m.Faces.Sum(fc => Math.Max(0, fc.VertexIndices.Count - 2)));
            CubesWithUv = cubesWithUv;
            CubesMissingUv = Math.Max(0, TotalCubes - CubesWithUv);
            BonesWithParent = bonesWithParent;
        }

        foreach (var w in scene.Metadata.Warnings)
        {
            if (string.IsNullOrWhiteSpace(w.Message))
            {
                continue;
            }

            if (string.Equals(w.Code, "BEDROCK_INVALID_CUBE", StringComparison.Ordinal) ||
                string.Equals(w.Code, "BEDROCK_INVALID_POLYMESH", StringComparison.Ordinal) ||
                w.Code.StartsWith("JSON", StringComparison.OrdinalIgnoreCase) ||
                w.SourceComponent.Contains("Bedrock", StringComparison.OrdinalIgnoreCase) ||
                w.SourceComponent.Contains(".cubes", StringComparison.OrdinalIgnoreCase) ||
                w.SourceComponent.Contains(".bones", StringComparison.OrdinalIgnoreCase) ||
                w.Message.Contains("cube", StringComparison.OrdinalIgnoreCase) ||
                w.Message.Contains("bone", StringComparison.OrdinalIgnoreCase))
            {
                if (!InvalidCubeWarnings.Contains(w.Message))
                {
                    InvalidCubeWarnings.Add(w.Message);
                }
            }
        }

        if (ErrorCubes > 0 || InvalidCubeWarnings.Count > 0)
        {
            HasInvalidCubeWarning = true;
            if (ErrorCubes > 0)
            {
                string summary = $"Detected {ErrorCubes} invalid/incomplete cube(s) out of {TotalCubes} source cube(s); {ValidCubes} valid cube(s) built.";
                InvalidCubeWarningMessage = InvalidCubeWarnings.Count > 0
                    ? $"{summary} {InvalidCubeWarnings[0]}"
                    : summary;
            }
            else
            {
                InvalidCubeWarningMessage = InvalidCubeWarnings[0];
            }
        }

        BoneCount = TotalBones;
        CubeCount = TotalCubes;

        // Texture discovery & validation
        if (TexturesFound == 0 && MissingTextures == 0)
        {
            bool hasTexture = CheckHasSkinTexture(scene, filePath, document);
            if (hasTexture)
            {
                TexturesFound = 1;
                MissingTextures = 0;
                HasMissingTextureWarning = false;
            }
            else
            {
                TexturesFound = 0;
                MissingTextures = Math.Max(1, TotalGeometries);
                HasMissingTextureWarning = true;
                MissingTextureWarningMessage = "Missing Texture: Không tìm thấy ảnh Skin tương ứng với Geometry.";
            }
        }
        else
        {
            HasMissingTextureWarning = MissingTextures > 0;
        }
    }

    private static bool CheckHasSkinTexture(Scene3D scene, string? explicitFilePath, BedrockGeometryDocument? document)
    {
        // 1. Check if any material has assigned diffuse/albedo texture
        foreach (var mat in scene.Materials.Materials)
        {
            if (mat.TextureSlots.TryGetValue("Albedo", out var slot) ||
                mat.TextureSlots.TryGetValue("Diffuse", out slot) ||
                mat.TextureSlots.TryGetValue("map_Kd", out slot))
            {
                if (!string.IsNullOrWhiteSpace(slot.Channel)) return true;
            }

            foreach (var key in new[] { "diffuseTexture", "voxel.textureReference" })
            {
                if (mat.CustomProperties.TryGetValue(key, out var prop) &&
                    prop.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(prop.GetString()))
                {
                    return true;
                }
            }
        }

        // 2. Resolve directory to search on disk
        string? baseDirectory = null;
        if (!string.IsNullOrWhiteSpace(explicitFilePath))
        {
            try
            {
                baseDirectory = File.Exists(explicitFilePath)
                    ? Path.GetDirectoryName(explicitFilePath)
                    : (Directory.Exists(explicitFilePath) ? explicitFilePath : null);
            }
            catch { }
        }

        if (string.IsNullOrEmpty(baseDirectory))
        {
            var src = scene.Metadata.Source?.OriginalFileName;
            if (!string.IsNullOrWhiteSpace(src))
            {
                try
                {
                    baseDirectory = File.Exists(src)
                        ? Path.GetDirectoryName(src)
                        : (Directory.Exists(src) ? src : null);
                }
                catch { }
            }
        }

        if (!string.IsNullOrEmpty(baseDirectory) && Directory.Exists(baseDirectory))
        {
            var searchDirs = new List<string>
            {
                baseDirectory,
                Path.Combine(baseDirectory, "textures", "entity"),
                Path.Combine(baseDirectory, "textures"),
                Path.Combine(baseDirectory, "textures", "models"),
                Path.Combine(baseDirectory, "texture")
            };

            var parent = Directory.GetParent(baseDirectory)?.FullName;
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                searchDirs.Add(Path.Combine(parent, "textures", "entity"));
                searchDirs.Add(Path.Combine(parent, "textures"));
                searchDirs.Add(parent);

                var grandparent = Directory.GetParent(parent)?.FullName;
                if (!string.IsNullOrEmpty(grandparent) && Directory.Exists(grandparent))
                {
                    searchDirs.Add(Path.Combine(grandparent, "textures", "entity"));
                    searchDirs.Add(Path.Combine(grandparent, "textures"));
                    searchDirs.Add(Path.Combine(grandparent, "textures", "models"));
                    searchDirs.Add(Path.Combine(grandparent, "texture"));
                }
            }

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "skin", "steve", "alex", "default", "texture"
            };

            string? sourceStemPath = !string.IsNullOrWhiteSpace(explicitFilePath)
                ? explicitFilePath
                : scene.Metadata.Source?.OriginalFileName;
            if (!string.IsNullOrWhiteSpace(sourceStemPath))
            {
                string fileStem = Path.GetFileNameWithoutExtension(sourceStemPath);
                if (!string.IsNullOrWhiteSpace(fileStem))
                {
                    candidates.Add(fileStem);
                    if (fileStem.EndsWith(".geo", StringComparison.OrdinalIgnoreCase) && fileStem.Length > 4)
                    {
                        candidates.Add(fileStem[..^4]);
                    }
                }
            }

            if (document != null)
            {
                foreach (var g in document.Geometries)
                {
                    string id = g.Description.Identifier;
                    if (!string.IsNullOrEmpty(id))
                    {
                        candidates.Add(id);
                        string trimmed = id.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase)
                            ? id[9..]
                            : id;
                        if (!string.IsNullOrWhiteSpace(trimmed))
                        {
                            candidates.Add(trimmed);
                            foreach (string seg in trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                candidates.Add(seg);
                            }
                        }
                    }
                }
            }

            foreach (var mat in scene.Materials.Materials)
            {
                string name = mat.Name;
                if (!string.IsNullOrEmpty(name))
                {
                    candidates.Add(name);
                    if (name.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase))
                    {
                        name = name[9..];
                    }
                    if (name.EndsWith("_material", StringComparison.OrdinalIgnoreCase))
                    {
                        name = name[..^9];
                    }
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        candidates.Add(name);
                        foreach (string seg in name.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            candidates.Add(seg);
                        }
                    }
                }
            }

            foreach (var dir in searchDirs)
            {
                if (!Directory.Exists(dir)) continue;

                foreach (var cand in candidates)
                {
                    string p = Path.Combine(dir, $"{cand}.png");
                    if (File.Exists(p)) return true;
                }

                try
                {
                    var pngs = Directory.GetFiles(dir, "*.png", SearchOption.TopDirectoryOnly);
                    if (pngs.Length == 1) return true;
                }
                catch { }
            }
        }

        return false;
    }

    /// <summary>
    /// Recalculates the underlying SceneNode's Mesh vertices using <see cref="BedrockCoordinateConverter"/>
    /// and notifies Viewport to refresh immediately.
    /// </summary>
    public void RecalculateCubeMesh(BedrockCubeItemViewModel cubeVm)
    {
        ArgumentNullException.ThrowIfNull(cubeVm);
        if (_currentScene is null || !cubeVm.NodeId.HasValue) return;

        var cubeNode = _currentScene.Graph.FindNode(cubeVm.NodeId.Value);
        if (cubeNode?.Object is null) return;

        Vector3D fallbackOrigin = cubeVm.SourceCube is { } srcOriginCube && srcOriginCube.Origin.IsFinite() ? srcOriginCube.Origin : Vector3D.Zero;
        Vector3D fallbackSize = cubeVm.SourceCube is { } srcSizeCube && srcSizeCube.Size.IsFinite() ? srcSizeCube.Size : Vector3D.One;
        Vector3D fallbackPivot = cubeVm.SourceCube?.Pivot is { } srcPivot && srcPivot.IsFinite()
            ? srcPivot
            : (cubeVm.SourceBone is { } srcPivotBone && srcPivotBone.Pivot.IsFinite() ? srcPivotBone.Pivot : Vector3D.Zero);
        Vector3D fallbackRot = cubeVm.SourceCube?.Rotation is { } srcRot && srcRot.IsFinite() ? srcRot : Vector3D.Zero;

        Vector3D origin = ParseVector3D(cubeVm.Origin, fallbackOrigin);
        Vector3D size = ParseVector3D(cubeVm.Size, fallbackSize);
        Vector3D pivot = ParseVector3D(cubeVm.Pivot, fallbackPivot);
        Vector3D rot = ParseVector3D(cubeVm.Rotation, fallbackRot);
        double safeInflate = float.IsFinite(cubeVm.Inflate)
            ? cubeVm.Inflate
            : (cubeVm.SourceCube?.Inflate is double srcInf && double.IsFinite(srcInf)
                ? srcInf
                : (cubeVm.SourceBone?.Inflate is double boneInf && double.IsFinite(boneInf) ? boneInf : 0.0));

        BedrockCubeUv? uv = null;
        if (!string.IsNullOrWhiteSpace(cubeVm.Uv))
        {
            if (cubeVm.Uv.Contains("PerFace", StringComparison.OrdinalIgnoreCase))
            {
                uv = cubeVm.SourceCube?.Uv?.Mode == BedrockUvMode.PerFaceUv
                    ? cubeVm.SourceCube.Uv
                    : BedrockCubeUv.CreatePerFaceUv();
            }
            else if (cubeVm.SourceCube?.Uv?.Mode == BedrockUvMode.BoxUv ||
                     !string.Equals(cubeVm.Uv, cubeVm.OriginalUv, StringComparison.Ordinal))
            {
                Vector2D fallbackUv = cubeVm.SourceCube?.Uv?.Mode == BedrockUvMode.BoxUv && cubeVm.SourceCube.Uv.BoxUvOffset.IsFinite()
                    ? cubeVm.SourceCube.Uv.BoxUvOffset
                    : Vector2D.Zero;
                Vector2D uvOffset = ParseVector2D(cubeVm.Uv, fallbackUv);
                uv = BedrockCubeUv.CreateBoxUv(uvOffset.X, uvOffset.Y);
            }
        }

        BedrockCube bedrockCube;
        if (cubeVm.SourceCube is not null &&
            string.Equals(cubeVm.Origin, cubeVm.OriginalOrigin, StringComparison.Ordinal) &&
            string.Equals(cubeVm.Size, cubeVm.OriginalSize, StringComparison.Ordinal) &&
            string.Equals(cubeVm.Pivot, cubeVm.OriginalPivot, StringComparison.Ordinal) &&
            string.Equals(cubeVm.Rotation, cubeVm.OriginalRotation, StringComparison.Ordinal) &&
            string.Equals(cubeVm.Uv, cubeVm.OriginalUv, StringComparison.Ordinal) &&
            Math.Abs(safeInflate - cubeVm.OriginalInflate) < 1e-6 &&
            cubeVm.Mirror == cubeVm.OriginalMirror)
        {
            bedrockCube = cubeVm.SourceCube;
        }
        else
        {
            bedrockCube = new BedrockCube
            {
                Origin = origin,
                Size = size,
                Pivot = pivot,
                Rotation = rot != Vector3D.Zero ? rot : null,
                Inflate = safeInflate,
                Mirror = cubeVm.Mirror,
                Uv = uv
            };
        }

        BedrockBone owningBone = cubeVm.SourceBone ?? new BedrockBone
        {
            Name = cubeVm.BoneName,
            Pivot = ParseVector3D(SelectedBone?.Pivot, Vector3D.Zero)
        };

        var desc = cubeVm.SourceDescription ?? new BedrockGeometryDescription
        {
            Identifier = cubeVm.GeometryId,
            TextureWidth = 64,
            TextureHeight = 64
        };

        Guid? matId = cubeVm.MaterialId;
        if (!matId.HasValue && cubeNode.Object.Meshes.Count > 0 && cubeNode.Object.Meshes[0].Faces.Count > 0)
        {
            matId = cubeNode.Object.Meshes[0].Faces[0].MaterialId;
        }

        MeshData newMesh = BedrockCoordinateConverter.BuildCubeMesh(
            bedrockCube,
            owningBone,
            desc,
            cubeNode.Name,
            matId);

        if (cubeNode.Object.Meshes.Count > 0)
        {
            var existingMesh = cubeNode.Object.Meshes[0];
            existingMesh.Vertices.Clear();
            existingMesh.Vertices.AddRange(newMesh.Vertices);
            existingMesh.Faces.Clear();
            existingMesh.Faces.AddRange(newMesh.Faces);
        }
        else
        {
            cubeNode.Object.Meshes.Add(newMesh);
        }

        // Synchronize node object properties
        cubeNode.Object.Properties["Origin"] = JsonSerializer.SerializeToElement(new[] { origin.X, origin.Y, origin.Z });
        cubeNode.Object.Properties["Size"] = JsonSerializer.SerializeToElement(new[] { size.X, size.Y, size.Z });
        cubeNode.Object.Properties["Pivot"] = JsonSerializer.SerializeToElement(new[] { pivot.X, pivot.Y, pivot.Z });
        cubeNode.Object.Properties["Rotation"] = JsonSerializer.SerializeToElement(new[] { rot.X, rot.Y, rot.Z });
        cubeNode.Object.Properties["Inflate"] = JsonSerializer.SerializeToElement(safeInflate);
        cubeNode.Object.Properties["Mirror"] = JsonSerializer.SerializeToElement(cubeVm.Mirror);

        cubeNode.Object.Properties["bedrock.origin"] = cubeNode.Object.Properties["Origin"];
        cubeNode.Object.Properties["bedrock.size"] = cubeNode.Object.Properties["Size"];
        cubeNode.Object.Properties["bedrock.pivot"] = cubeNode.Object.Properties["Pivot"];
        cubeNode.Object.Properties["bedrock.rotation"] = cubeNode.Object.Properties["Rotation"];
        cubeNode.Object.Properties["bedrock.inflate"] = cubeNode.Object.Properties["Inflate"];
        cubeNode.Object.Properties["bedrock.mirror"] = cubeNode.Object.Properties["Mirror"];

        if (uv?.Mode == BedrockUvMode.PerFaceUv)
        {
            cubeNode.Object.Properties["UV"] = JsonSerializer.SerializeToElement("PerFace");
            cubeNode.Object.Properties["bedrock.uv"] = cubeNode.Object.Properties["UV"];
            cubeNode.Object.Properties["bedrock.uvMode"] = JsonSerializer.SerializeToElement(nameof(BedrockUvMode.PerFaceUv));
            cubeNode.Object.Properties.Remove("bedrock.boxUvOffset");
        }
        else if (uv?.Mode == BedrockUvMode.BoxUv)
        {
            string formattedUv = FormatVector2(uv.BoxUvOffset);
            cubeNode.Object.Properties["UV"] = JsonSerializer.SerializeToElement(formattedUv);
            cubeNode.Object.Properties["bedrock.uv"] = cubeNode.Object.Properties["UV"];
            cubeNode.Object.Properties["bedrock.uvMode"] = JsonSerializer.SerializeToElement(nameof(BedrockUvMode.BoxUv));
            cubeNode.Object.Properties["bedrock.boxUvOffset"] = JsonSerializer.SerializeToElement(new[] { uv.BoxUvOffset.X, uv.BoxUvOffset.Y });
        }
        else
        {
            cubeNode.Object.Properties["UV"] = JsonSerializer.SerializeToElement("None");
            cubeNode.Object.Properties["bedrock.uv"] = cubeNode.Object.Properties["UV"];
            cubeNode.Object.Properties["bedrock.uvMode"] = JsonSerializer.SerializeToElement("None");
            cubeNode.Object.Properties.Remove("bedrock.boxUvOffset");
        }

        if (_inspector is not null)
        {
            _inspector.InspectUsmNode(cubeNode, _currentScene);
        }

        CubeMeshUpdated?.Invoke(this, cubeVm);
        ViewportRefresher?.Invoke();
    }

    [RelayCommand]
    public void ResetTransform()
    {
        SelectedCube?.ResetTransform();
    }

    [RelayCommand]
    public void SelectBone(BedrockBoneNodeViewModel? bone)
    {
        SelectedBone = bone;
        if (bone is null) return;

        bone.IsSelected = true;

        if (bone.Cubes.Count > 0)
        {
            SelectCube(bone.Cubes[0]);
        }
        else
        {
            SelectedCube = null;
        }
    }

    [RelayCommand]
    public void SelectCube(BedrockCubeItemViewModel? cube)
    {
        SelectedCube = cube;
        if (cube is null) return;

        // Ensure SelectedBone reflects the cube's owning bone
        if (SelectedBone is null || !SelectedBone.Cubes.Contains(cube))
        {
            var owningBone = GetAllBones(RootBones).FirstOrDefault(b => b.Cubes.Contains(cube))
                             ?? (!string.IsNullOrEmpty(cube.BoneName)
                                 ? GetAllBones(RootBones).FirstOrDefault(b => b.Name == cube.BoneName)
                                 : null);
            if (owningBone is not null)
            {
                SelectedBone = owningBone;
            }
        }

        // Update selection flags across all cubes
        foreach (var c in GetAllCubes())
        {
            c.IsSelected = ReferenceEquals(c, cube);
        }

        // Notify Viewport via events and delegate
        string? targetNodeId = cube.NodeId?.ToString();
        if (!string.IsNullOrEmpty(targetNodeId))
        {
            ViewportNodeSelector?.Invoke(targetNodeId);
            CubeHighlightRequested?.Invoke(this, targetNodeId);
            CubeSelected?.Invoke(this, targetNodeId);
        }

        CubeSelectionChanged?.Invoke(this, cube);

        // Display full cube properties in Object Inspector
        if (_inspector is not null && _currentScene is not null && cube.NodeId.HasValue)
        {
            var node = _currentScene.Graph.FindNode(cube.NodeId.Value);
            if (node is not null)
            {
                _inspector.InspectUsmNode(node, _currentScene);
            }
        }
    }

    /// <summary>
    /// Highlights and selects a bone or cube in the hierarchy by its SceneNode ID or name
    /// (e.g. when selected in the 3D Viewport), expanding the owning tree branch and updating the Inspector.
    /// </summary>
    public void SelectNodeById(string? nodeId)
    {
        if (string.IsNullOrEmpty(nodeId))
        {
            SelectedCube = null;
            return;
        }

        if (SelectedCube is not null &&
            (string.Equals(SelectedCube.NodeId?.ToString(), nodeId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(SelectedCube.CubeId, nodeId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(SelectedCube.Name, nodeId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var candidateBones = Geometries.Count > 0
            ? Geometries.SelectMany(g => GetAllBones(g.Bones))
            : GetAllBones(RootBones);

        foreach (var bone in candidateBones)
        {
            var matchingCube = bone.Cubes.FirstOrDefault(c =>
                string.Equals(c.NodeId?.ToString(), nodeId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.CubeId, nodeId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Name, nodeId, StringComparison.OrdinalIgnoreCase));

            if (matchingCube is not null)
            {
                SelectedGeometry = Geometries.FirstOrDefault(g => GetAllBones(g.Bones).Any(b => ReferenceEquals(b, bone)))
                                   ?? Geometries.FirstOrDefault();
                SelectedBone = bone;
                SelectedCube = matchingCube;

                if (SelectedGeometry is not null) SelectedGeometry.IsExpanded = true;
                bone.IsExpanded = true;
                bone.IsSelected = true;

                foreach (var c in GetAllCubes())
                {
                    c.IsSelected = ReferenceEquals(c, matchingCube);
                }

                if (_inspector is not null && _currentScene is not null && matchingCube.NodeId.HasValue)
                {
                    var node = _currentScene.Graph.FindNode(matchingCube.NodeId.Value);
                    if (node is not null)
                    {
                        _inspector.InspectUsmNode(node, _currentScene);
                    }
                }
                return;
            }

            if (string.Equals(bone.NodeId?.ToString(), nodeId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(bone.Name, nodeId, StringComparison.OrdinalIgnoreCase))
            {
                SelectedGeometry = Geometries.FirstOrDefault(g => GetAllBones(g.Bones).Any(b => ReferenceEquals(b, bone)))
                                   ?? Geometries.FirstOrDefault();
                SelectedBone = bone;
                if (SelectedGeometry is not null) SelectedGeometry.IsExpanded = true;
                bone.IsExpanded = true;
                bone.IsSelected = true;

                if (bone.Cubes.Count > 0)
                {
                    SelectCube(bone.Cubes[0]);
                }
                return;
            }
        }
    }

    /// <summary>
    /// Alias for <see cref="SelectNodeById(string?)"/> specifically for cube selection from Viewport.
    /// </summary>
    public void SelectCubeByNodeId(string? nodeId) => SelectNodeById(nodeId);

    [RelayCommand]
    public void TogglePivots()
    {
        ShowPivotGizmos = !ShowPivotGizmos;
    }

    [RelayCommand]
    public void ToggleBoneConnections()
    {
        ShowBoneConnections = !ShowBoneConnections;
    }

    private IEnumerable<BedrockBoneNodeViewModel> GetAllBones(IEnumerable<BedrockBoneNodeViewModel> rootBones)
    {
        foreach (var bone in rootBones)
        {
            yield return bone;
            foreach (var child in GetAllBones(bone.Children))
            {
                yield return child;
            }
        }
    }

    private IEnumerable<BedrockCubeItemViewModel> GetAllCubes()
    {
        foreach (var geo in Geometries)
        {
            foreach (var bone in GetAllBones(geo.Bones))
            {
                foreach (var cube in bone.Cubes)
                {
                    yield return cube;
                }
            }
        }

        foreach (var bone in GetAllBones(RootBones))
        {
            foreach (var cube in bone.Cubes)
            {
                yield return cube;
            }
        }
    }

    private static string FormatNumber(double value)
    {
        if (!double.IsFinite(value)) return "0";
        double normalized = value == 0 ? 0.0 : value;
        return normalized.ToString("G15", CultureInfo.InvariantCulture);
    }

    private static string FormatVector3(Vector3D v) =>
        $"{FormatNumber(v.X)}, {FormatNumber(v.Y)}, {FormatNumber(v.Z)}";

    private static string FormatRotation3(Vector3D v) =>
        $"{FormatNumber(v.X)}°, {FormatNumber(v.Y)}°, {FormatNumber(v.Z)}°";

    private static string FormatVector2(Vector2D v) =>
        $"{FormatNumber(v.X)}, {FormatNumber(v.Y)}";

    public static Vector3D ParseVector3D(string? input, Vector3D fallback = default)
    {
        Vector3D safeFallback = fallback.IsFinite() ? fallback : Vector3D.Zero;
        if (string.IsNullOrWhiteSpace(input)) return safeFallback;
        var cleaned = input.Replace("°", "").Replace("[", "").Replace("]", "");
        var parts = cleaned.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            return new Vector3D(x, y, z);
        }
        return safeFallback;
    }

    public static Vector2D ParseVector2D(string? input, Vector2D fallback = default)
    {
        Vector2D safeFallback = fallback.IsFinite() ? fallback : Vector2D.Zero;
        if (string.IsNullOrWhiteSpace(input)) return safeFallback;
        var cleaned = input.Replace("[", "").Replace("]", "");
        var parts = cleaned.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
            double.IsFinite(x) && double.IsFinite(y))
        {
            return new Vector2D(x, y);
        }
        return safeFallback;
    }

    private static string? GetPropString(Dictionary<string, JsonElement>? props, string key1, string key2)
    {
        if (props is null) return null;
        if (props.TryGetValue(key1, out var elem) || props.TryGetValue(key2, out elem))
        {
            if (elem.ValueKind == JsonValueKind.String) return elem.GetString();
            if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out double d)) return FormatNumber(d);
            if (elem.ValueKind == JsonValueKind.Array)
            {
                var items = elem.EnumerateArray().Select(e =>
                    e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double itemD)
                        ? FormatNumber(itemD)
                        : e.ToString()).ToArray();
                return string.Join(", ", items);
            }
            return elem.ToString();
        }
        return null;
    }

    private static bool TryGetIntProperty(Dictionary<string, JsonElement>? props, string key, out int value)
    {
        value = 0;
        if (props is null || !props.TryGetValue(key, out var elem))
        {
            return false;
        }

        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out value))
        {
            return true;
        }

        if (elem.ValueKind == JsonValueKind.String && int.TryParse(elem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }

    private static bool CreatesBoneVmCycle(
        BedrockBoneNodeViewModel child,
        BedrockBoneNodeViewModel candidateParent,
        Dictionary<BedrockBoneNodeViewModel, BedrockBoneNodeViewModel> parentMap)
    {
        var cursor = candidateParent;
        var visited = new HashSet<BedrockBoneNodeViewModel>(ReferenceEqualityComparer.Instance);
        while (cursor is not null)
        {
            if (ReferenceEquals(cursor, child) || !visited.Add(cursor))
            {
                return true;
            }

            parentMap.TryGetValue(cursor, out cursor);
        }

        return false;
    }
}

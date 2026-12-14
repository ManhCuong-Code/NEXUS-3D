using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Application.Models;
using NEXUS3D.Conversion.Abstractions.Interfaces;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Editor.Abstractions;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Rendering.Contracts;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Profiles;

namespace NEXUS3D.App.ViewModels;

/// <summary>
/// Primary Workspace ViewModel coordinating the 3D Viewport, Multi-Tab documents,
/// Camera, Specialized Workspaces (Mesh, Block, Voxel, Bedrock), and Conversion Assistant.
/// </summary>
public sealed partial class ViewportViewModel : BaseViewModel
{
    private readonly IRenderService _renderService;
    private readonly IWorkspaceSceneSession _workspaceSession;
    private readonly ITransformService _transformService;
    private readonly ISelectionService _selectionService;
    private readonly IUndoRedoService _undoRedoService;
    private readonly IPivotService _pivotService;
    private readonly IFileClassificationService _fileClassificationService;
    private readonly IConversionCompatibilityService _compatibilityService;
    private readonly IConversionExecutor _conversionExecutor;
    private readonly INotificationService _notificationService;
    private readonly IFormatRegistry _formatRegistry;
    private readonly ILogger<ViewportViewModel> _logger;

    private bool _isLoadingFileInternally;
    private bool _suppressSessionSyncInTabChange;
    private Task _pendingSceneSyncTask = Task.CompletedTask;

    public Task WaitForPendingSceneLoadAsync() => _pendingSceneSyncTask;

    public bool IsLastSceneLoadCancelled { get; private set; }

    public CameraViewModel Camera { get; }
    public RenderSettingsViewModel Settings { get; }
    public SceneHierarchyViewModel Hierarchy { get; }
    public ObjectInspectorViewModel Inspector { get; }
    public BoneHierarchyViewModel Skeletons { get; }

    public BlockWorkspaceViewModel BlockWorkspace { get; }
    public VoxelWorkspaceViewModel VoxelWorkspace { get; }
    public BedrockWorkspaceViewModel BedrockWorkspace { get; }

    public ObservableCollection<WorkspaceDocumentTab> Tabs { get; } = [];

    [ObservableProperty]
    private WorkspaceDocumentTab? _activeTab;

    [ObservableProperty]
    private RenderScene? _scene;

    [ObservableProperty]
    private Scene3D? _rawUsmScene;

    [ObservableProperty]
    private string _loadedModelName = "No Model Loaded";

    [ObservableProperty]
    private string _loadedFilePath = string.Empty;

    // --- Active Editor State ---
    [ObservableProperty]
    private EditorToolType _activeTool = EditorToolType.Select;

    [ObservableProperty]
    private TransformSpace _activeSpace = TransformSpace.World;

    [ObservableProperty]
    private bool _snappingEnabled;

    [ObservableProperty]
    private string? _selectedNodeId;

    [ObservableProperty]
    private string? _highlightedBlockId;

    [ObservableProperty]
    private VoxelPosition? _highlightedBlockCoord;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    private string? _warningMessage;

    [ObservableProperty]
    private string? _warningDetails;

    public bool HasWarning => !string.IsNullOrWhiteSpace(WarningMessage);

    public ITransformService TransformService => _transformService;
    public ISelectionService SelectionService => _selectionService;
    public IUndoRedoService UndoRedoService => _undoRedoService;
    public IPivotService PivotService => _pivotService;

    public ViewportViewModel(
        IRenderService renderService,
        IWorkspaceSceneSession workspaceSession,
        ITransformService transformService,
        ISelectionService selectionService,
        IUndoRedoService undoRedoService,
        IPivotService pivotService,
        IFileClassificationService fileClassificationService,
        IConversionCompatibilityService compatibilityService,
        IConversionExecutor conversionExecutor,
        INotificationService notificationService,
        IFormatRegistry formatRegistry,
        CameraViewModel camera,
        RenderSettingsViewModel settings,
        SceneHierarchyViewModel hierarchy,
        ObjectInspectorViewModel inspector,
        BoneHierarchyViewModel skeletons,
        BlockWorkspaceViewModel blockWorkspace,
        VoxelWorkspaceViewModel voxelWorkspace,
        BedrockWorkspaceViewModel bedrockWorkspace,
        ILogger<ViewportViewModel> logger)
    {
        _renderService = renderService;
        _workspaceSession = workspaceSession;
        _transformService = transformService;
        _selectionService = selectionService;
        _undoRedoService = undoRedoService;
        _pivotService = pivotService;
        _fileClassificationService = fileClassificationService;
        _compatibilityService = compatibilityService;
        _conversionExecutor = conversionExecutor;
        _notificationService = notificationService;
        _formatRegistry = formatRegistry;

        Camera = camera;
        Settings = settings;
        Hierarchy = hierarchy;
        Inspector = inspector;
        Skeletons = skeletons;

        BlockWorkspace = blockWorkspace;
        VoxelWorkspace = voxelWorkspace;
        BedrockWorkspace = bedrockWorkspace;

        _logger = logger;

        Title = "3D Viewport Workspace";
        Subtitle = "Universal real-time rendering, multi-format inspection, and interactive 3D editing engine.";

        Hierarchy.NodeSelected += OnHierarchyNodeSelected;
        Skeletons.BoneSelected += OnSkeletonBoneSelected;
        Settings.SettingsChanged += OnSettingsChanged;

        _selectionService.SelectionChanged += OnSelectionServiceChanged;
        _workspaceSession.SceneChanged += OnWorkspaceSessionSceneChanged;
        BlockWorkspace.BlockHighlightRequested += (s, blockId) => HighlightedBlockId = blockId;
        BlockWorkspace.BlockCoordinateSelected += (s, coord) => HighlightedBlockCoord = coord;

        BedrockWorkspace.ViewportNodeSelector = SelectNode;
        BedrockWorkspace.CubeHighlightRequested += (s, id) => SelectNode(id);
        BedrockWorkspace.CubeSelected += (s, id) => SelectNode(id);
    }

    partial void OnActiveTabChanged(WorkspaceDocumentTab? oldValue, WorkspaceDocumentTab? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.CameraState = Camera.CurrentCamera;
            oldValue.Settings = Settings.CurrentSettings;
        }

        if (newValue is null)
        {
            RawUsmScene = null;
            Scene = null;
            LoadedModelName = "No Model Loaded";
            LoadedFilePath = string.Empty;
            Hierarchy.RootNodes.Clear();
            Skeletons.RootBones.Clear();
            _selectionService.ClearSelection();
            Inspector.Clear();
            ClearWarning();
            return;
        }

        RawUsmScene = newValue.RawUsmScene;
        Scene = newValue.RenderScene;
        LoadedModelName = newValue.Title;
        LoadedFilePath = newValue.FilePath;

        if (newValue.CameraState != default)
        {
            Camera.CurrentCamera = newValue.CameraState;
        }

        if (newValue.RenderScene is not null)
        {
            Hierarchy.LoadScene(newValue.RenderScene);
            Skeletons.LoadSkeletons(newValue.RenderScene.Skeletons);
        }

        // Activate specialized workspace based on document category
        if (newValue.RawUsmScene is not null)
        {
            ActivateSpecializedWorkspace(newValue);

            if (!_suppressSessionSyncInTabChange &&
                (!ReferenceEquals(newValue.RawUsmScene, _workspaceSession.ActiveScene) ||
                 !string.Equals(newValue.FilePath, _workspaceSession.ActiveFilePath, StringComparison.OrdinalIgnoreCase)))
            {
                _workspaceSession.SetActiveScene(newValue.RawUsmScene, newValue.FilePath, newValue.FormatDescriptor);
            }
        }

        RefreshWarningsForTab(newValue, publishNotification: false);

        _selectionService.ClearSelection();
        Inspector.Clear();
    }

    private void ActivateSpecializedWorkspace(WorkspaceDocumentTab tab)
    {
        if (tab.RawUsmScene is null) return;

        switch (tab.Category)
        {
            case FormatCategory.MinecraftSchematic:
                BlockWorkspace.LoadFromScene(tab.RawUsmScene);
                break;
            case FormatCategory.VoxelModel:
                VoxelWorkspace.LoadFromScene(tab.RawUsmScene);
                break;
            case FormatCategory.BedrockGeometry:
                BedrockWorkspace.LoadFromScene(
                    tab.RawUsmScene,
                    string.IsNullOrWhiteSpace(tab.FilePath) ? null : tab.FilePath);
                break;
        }
    }

    private async void OnWorkspaceSessionSceneChanged(object? sender, SceneSessionChangedEventArgs e)
    {
        if (_isLoadingFileInternally)
        {
            return;
        }

        if (e.Scene is not null && !ReferenceEquals(e.Scene, RawUsmScene))
        {
            var syncTask = LoadSceneModelAsync(e.Scene, e.FilePath, formatDescriptor: e.Format);
            _pendingSceneSyncTask = syncTask;
            try
            {
                await syncTask;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to synchronize workspace scene to viewport.");
            }
        }
        else if (e.Scene is null && Tabs.Count == 0)
        {
            RawUsmScene = null;
            Scene = null;
            LoadedModelName = "No Model Loaded";
            LoadedFilePath = string.Empty;
            Hierarchy.RootNodes.Clear();
            Skeletons.RootBones.Clear();
            _selectionService.ClearSelection();
            Inspector.Clear();
            ClearWarning();
        }
    }

    [RelayCommand]
    private void DismissError() => ClearError();

    [RelayCommand]
    private void DismissWarning()
    {
        ClearWarning();
        if (ActiveTab is not null)
        {
            ActiveTab.IsWarningDismissed = true;
        }
    }

    private void ClearWarning()
    {
        WarningMessage = null;
        WarningDetails = null;
    }

    private void RefreshWarningsForTab(WorkspaceDocumentTab? tab, bool publishNotification)
    {
        if (tab?.RawUsmScene is null || tab.IsWarningDismissed)
        {
            ClearWarning();
            return;
        }

        string? msg = BuildSceneWarningMessage(tab.RawUsmScene, tab.Category);
        WarningMessage = msg;

        if (publishNotification && !string.IsNullOrWhiteSpace(msg))
        {
            _notificationService.Publish(
                "Model Loaded with Warnings",
                msg,
                NotificationSeverity.Warning,
                "Viewport");
        }
    }

    [RelayCommand]
    private async Task SelectBedrockSkinAsync()
    {
        if (ActiveTab is not { RawUsmScene: { } source, Category: FormatCategory.BedrockGeometry } tab) return;
        var picker = new OpenFileDialog { Filter = "PNG (*.png)|*.png", Title = "Chọn ảnh skin Bedrock" };
        if (picker.ShowDialog() != true) return;
        try
        {
            using var input = File.OpenRead(picker.FileName);
            _ = new System.Windows.Media.Imaging.PngBitmapDecoder(input,
                System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            WarningMessage = $"Không đọc được ảnh PNG. {ex.Message}";
            return;
        }
        foreach (var mat in source.Materials.Materials)
            mat.CustomProperties["diffuseTexture"] = System.Text.Json.JsonSerializer.SerializeToElement(picker.FileName);
        await RefreshPreviewAsync(tab, source);
    }

    [RelayCommand]
    private async Task SelectBlockPackAsync()
    {
        if (ActiveTab is not { RawUsmScene: { } source, Category: FormatCategory.MinecraftSchematic } tab) return;
        var picker = new OpenFolderDialog { Title = "Chọn thư mục resource pack chứa assets" };
        if (picker.ShowDialog() != true) return;
        await ApplyPackAsync(picker.FolderName, tab, source);
    }

    [RelayCommand]
    private async Task OpenBlockArchiveAsync()
    {
        if (ActiveTab is not { RawUsmScene: { } source, Category: FormatCategory.MinecraftSchematic } tab) return;
        var picker = new OpenFileDialog { Filter = "Minecraft resource pack|*.zip;*.jar;*.mcpack" };
        if (picker.ShowDialog() != true) return;
        try
        {
            var root = await Task.Run(() => NEXUS3D.Rendering.Services.BlockPackArchive.ExtractPack(picker.FileName));
            await ApplyPackAsync(root, tab, source);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            WarningMessage = $"Không thể đọc resource pack. {ex.Message}";
        }
    }

    private async Task ApplyPackAsync(string folder, WorkspaceDocumentTab tab, Scene3D source)
    {
        static bool IsPack(string path) => Directory.Exists(Path.Combine(path, "assets")) ||
            Directory.Exists(Path.Combine(path, "textures", "blocks"));
        var root = IsPack(folder) ? folder : Directory.EnumerateDirectories(folder).FirstOrDefault(IsPack);
        if (root == null)
        {
            WarningMessage = "Không tìm thấy assets hoặc textures/blocks trong gói.";
            return;
        }
        _renderService.UpdateSettings(_renderService.Settings with { BlockResourcePack = root });
        await RefreshPreviewAsync(tab, source);
    }

    private async Task RefreshPreviewAsync(WorkspaceDocumentTab tab, Scene3D source)
    {
        var preview = await _renderService.LoadSceneAsync(source);
        tab.RenderScene = preview;
        tab.UpdateStats(preview);
        tab.IsWarningDismissed = false;
        if (ActiveTab == tab)
        {
            Scene = preview;
            ActivateSpecializedWorkspace(tab);
            RefreshWarningsForTab(tab, publishNotification: false);
        }
    }

    private string? BuildSceneWarningMessage(Scene3D sceneModel, FormatCategory category)
    {
        var messages = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? bedrockSummary = null;
        if (category == FormatCategory.MinecraftSchematic && Scene is { } preview)
        {
            if (preview.MissingBlockAssets.Count > 0)
                messages.Add($"Resource pack thiếu mô hình hoặc ảnh cho {preview.MissingBlockAssets.Count} loại block: {string.Join(", ", preview.MissingBlockAssets.Order().Take(8))}.");
            else if (!preview.HasBlockResourcePack)
                messages.Add("Chọn resource pack để hiển thị hình dạng và texture từng block.");
        }

        if (category == FormatCategory.BedrockGeometry &&
            BedrockWorkspace.HasInvalidCubeWarning &&
            !string.IsNullOrWhiteSpace(BedrockWorkspace.InvalidCubeWarningMessage))
        {
            bedrockSummary = BedrockWorkspace.InvalidCubeWarningMessage.Trim();
            if (seen.Add(bedrockSummary))
            {
                messages.Add(bedrockSummary);
            }
        }

        foreach (var w in sceneModel.Metadata.Warnings)
        {
            if (string.IsNullOrWhiteSpace(w.Message))
            {
                continue;
            }

            string rawMsg = w.Message.Trim();
            if (!string.IsNullOrEmpty(bedrockSummary) &&
                bedrockSummary.Contains(rawMsg, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string formatted = string.IsNullOrWhiteSpace(w.Code)
                ? rawMsg
                : $"[{w.Code.Trim()}] {rawMsg}";

            if (seen.Add(formatted))
            {
                messages.Add(formatted);
            }
        }

        WarningDetails = string.Join(Environment.NewLine, messages);
        if (messages.Count == 0)
        {
            return null;
        }

        const int maxItems = 3;
        string joined = string.Join(" | ", messages.Take(maxItems));
        if (messages.Count > maxItems)
        {
            joined += $" (+{messages.Count - maxItems} more warning(s))";
        }

        return joined;
    }

    public async Task LoadSceneModelAsync(
        Scene3D sceneModel,
        string? sourcePath = null,
        CancellationToken cancellationToken = default,
        FormatCategory? categoryOverride = null,
        IFormatDescriptor? formatDescriptor = null)
    {
        ArgumentNullException.ThrowIfNull(sceneModel);

        IsLastSceneLoadCancelled = false;

        try
        {
            IsBusy = true;
            ClearError();
            ClearWarning();
            StatusMessage = $"Preparing 3D render scene for '{sceneModel.Name}'...";

            var rScene = await _renderService.LoadSceneAsync(sceneModel, cancellationToken);
            RawUsmScene = sceneModel;
            Scene = rScene;
            LoadedModelName = sceneModel.Name;
            LoadedFilePath = sourcePath ?? string.Empty;

            Hierarchy.LoadScene(rScene);
            Skeletons.LoadSkeletons(rScene.Skeletons);
            _selectionService.ClearSelection();
            Inspector.Clear();

            IFormatDescriptor? resolvedDescriptor = ResolveDescriptorForScene(sceneModel, sourcePath, formatDescriptor);
            FormatCategory category = categoryOverride ?? ResolveCategoryForScene(sceneModel, sourcePath, resolvedDescriptor);
            ModelFormatType formatType = resolvedDescriptor?.FormatType ?? ModelFormatType.Unknown;
            var profileType = category switch
            {
                FormatCategory.PolygonMesh => ViewerProfileType.Mesh,
                FormatCategory.MinecraftSchematic => ViewerProfileType.Block,
                FormatCategory.VoxelModel => ViewerProfileType.Voxel,
                FormatCategory.BedrockGeometry => ViewerProfileType.BedrockGeometry,
                _ => ViewerProfileType.Generic
            };
            var profile = ViewerProfileRegistry.GetProfile(profileType);

            // Resolve or update tab
            var existingTab = Tabs.FirstOrDefault(t => !string.IsNullOrEmpty(sourcePath) && string.Equals(t.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            if (existingTab is null)
            {
                var tab = new WorkspaceDocumentTab
                {
                    Title = string.IsNullOrWhiteSpace(sceneModel.Name) ? (Path.GetFileName(sourcePath) ?? "Model") : sceneModel.Name,
                    FilePath = sourcePath ?? string.Empty,
                    FormatType = formatType,
                    FormatDescriptor = resolvedDescriptor,
                    Category = category,
                    ViewerProfile = profile,
                    RawUsmScene = sceneModel,
                    RenderScene = rScene,
                    CameraState = Camera.CurrentCamera,
                    Settings = Settings.CurrentSettings
                };
                tab.UpdateStats(rScene);
                Tabs.Add(tab);

                _suppressSessionSyncInTabChange = true;
                try
                {
                    ActiveTab = tab;
                }
                finally
                {
                    _suppressSessionSyncInTabChange = false;
                }
            }
            else
            {
                bool wasAlreadyActive = ReferenceEquals(ActiveTab, existingTab);
                existingTab.IsWarningDismissed = false;
                existingTab.Title = string.IsNullOrWhiteSpace(sceneModel.Name) ? (Path.GetFileName(sourcePath) ?? existingTab.Title) : sceneModel.Name;
                existingTab.FormatType = formatType;
                existingTab.FormatDescriptor = resolvedDescriptor;
                existingTab.Category = category;
                existingTab.ViewerProfile = profile;
                existingTab.RawUsmScene = sceneModel;
                existingTab.RenderScene = rScene;
                existingTab.UpdateStats(rScene);

                _suppressSessionSyncInTabChange = true;
                try
                {
                    ActiveTab = existingTab;
                }
                finally
                {
                    _suppressSessionSyncInTabChange = false;
                }

                if (wasAlreadyActive)
                {
                    ActivateSpecializedWorkspace(existingTab);
                }
            }

            RefreshWarningsForTab(ActiveTab, publishNotification: true);
            FocusModel();

            StatusMessage = sceneModel.Metadata.Source?.ImportOptions.TryGetValue("declaredElementCount", out var declared) == true
                ? $"Đã nạp {rScene.TotalVoxels}/{declared} phần tử của '{sceneModel.Name}'."
                : $"Loaded '{sceneModel.Name}' ({rScene.TotalTriangles:N0} triangles, {rScene.TotalVoxels:N0} voxels).";
        }
        catch (OperationCanceledException)
        {
            IsLastSceneLoadCancelled = true;
            _logger.LogInformation("Scene load into viewport was cancelled for '{ModelName}'.", sceneModel.Name);
            StatusMessage = "Scene load cancelled.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load scene model into viewport");
            Scene = null;
            RawUsmScene = null;
            LoadedModelName = "Load Failed";
            LoadedFilePath = string.Empty;
            Hierarchy.RootNodes.Clear();
            Skeletons.RootBones.Clear();
            _selectionService.ClearSelection();
            Inspector.Clear();
            ClearWarning();
            ErrorMessage = $"Error rendering scene: {ex.Message}";
            StatusMessage = "Failed to render scene.";
            _notificationService.Publish("Load Error", ErrorMessage, NotificationSeverity.Error, "Viewport");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadFileAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        FormatCategory? categoryOverride = null)
    {
        ClearError();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            ClearWarning();
            ErrorMessage = "Specified model file does not exist.";
            _notificationService.Publish("Load Error", ErrorMessage, NotificationSeverity.Error, "Viewport");
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = $"Reading model '{Path.GetFileName(filePath)}'...";

            _isLoadingFileInternally = true;
            var loadResult = await _workspaceSession.LoadFileIntoSessionAsync(filePath, cancellationToken);
            _isLoadingFileInternally = false;

            if (loadResult.IsFailure || loadResult.Value is null)
            {
                ClearWarning();
                ErrorMessage = loadResult.ErrorMessage ?? "Failed to parse model.";
                _notificationService.Publish("Load Error", ErrorMessage, NotificationSeverity.Error, "Viewport");
                return;
            }

            await LoadSceneModelAsync(
                loadResult.Value,
                filePath,
                cancellationToken,
                categoryOverride,
                _workspaceSession.ActiveFormat);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading model file {Path}", filePath);
            ClearWarning();
            ErrorMessage = $"Failed to open model: {ex.Message}";
            _notificationService.Publish("Load Error", ErrorMessage, NotificationSeverity.Error, "Viewport");
        }
        finally
        {
            _isLoadingFileInternally = false;
            IsBusy = false;
        }
    }

    public async Task InspectAndOpenFileAsync(string filePath, bool showInspectionDialog = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            ErrorMessage = "Specified model file does not exist.";
            _notificationService.Publish("Load Error", ErrorMessage, NotificationSeverity.Error, "Viewport");
            return;
        }

        var report = _fileClassificationService.ClassifyFile(filePath);
        var initialCategory = report.Category;

        if (showInspectionDialog)
        {
            var inspectionVm = new FileOpenInspectionViewModel(report);
            var window = new Views.FileOpenInspectionWindow(inspectionVm)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };

            bool? dialogResult = window.ShowDialog();
            if (dialogResult != true) return;
        }

        FormatCategory? categoryOverride = showInspectionDialog && report.Category != initialCategory
            ? report.Category
            : null;

        await LoadFileAsync(filePath, categoryOverride: categoryOverride);
    }

    [RelayCommand]
    public async Task OpenNewTabAsync()
    {
        var ofd = new OpenFileDialog
        {
            Title = "Open 3D Model in New Tab",
            Filter = _formatRegistry.BuildFileDialogFilter(includeAllSupported: true)
        };

        if (ofd.ShowDialog() == true)
        {
            await InspectAndOpenFileAsync(ofd.FileName, showInspectionDialog: true);
        }
    }

    [RelayCommand]
    public void SelectTab(WorkspaceDocumentTab? tab)
    {
        if (tab is not null)
        {
            ActiveTab = tab;
        }
    }

    [RelayCommand]
    public void CloseTab(WorkspaceDocumentTab? tab)
    {
        if (tab is null) return;

        int index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);

        if (ActiveTab == tab)
        {
            if (Tabs.Count > 0)
            {
                int newIndex = Math.Clamp(index, 0, Tabs.Count - 1);
                ActiveTab = Tabs[newIndex];
            }
            else
            {
                ActiveTab = null;
            }
        }
    }

    [RelayCommand]
    public void ConvertActiveModel()
    {
        if (RawUsmScene is null)
        {
            ErrorMessage = "Please load a 3D model first before opening the Conversion Assistant.";
            return;
        }

        var sourceFormat = ActiveTab?.FormatType ?? ModelFormatType.Unknown;
        if (sourceFormat == ModelFormatType.Unknown && !string.IsNullOrEmpty(LoadedFilePath))
        {
            var rep = _fileClassificationService.ClassifyFile(LoadedFilePath);
            sourceFormat = rep.FormatType;
        }

        var convertVm = new ConvertModelDialogViewModel(
            RawUsmScene,
            LoadedFilePath,
            sourceFormat,
            _compatibilityService,
            _conversionExecutor);

        convertVm.OpenConvertedFileRequested += async (s, path) =>
        {
            await InspectAndOpenFileAsync(path, showInspectionDialog: false);
        };

        var window = new Views.ConvertModelWindow(convertVm)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };

        window.ShowDialog();
    }

    private IFormatDescriptor? ResolveDescriptorForScene(Scene3D scene, string? path, IFormatDescriptor? hint)
    {
        string? origFormatId = scene.Metadata.Source?.OriginalFormatId;
        if (string.Equals(origFormatId, "voxel:json", StringComparison.OrdinalIgnoreCase))
        {
            return _formatRegistry.GetByFormatType(ModelFormatType.VoxelJson) ?? hint;
        }

        if (scene.Skeletons.Count > 0 ||
            (!string.IsNullOrWhiteSpace(origFormatId) && origFormatId.Contains("bedrock", StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(scene.Metadata.Source?.OriginalExtension, ".geo.json", StringComparison.OrdinalIgnoreCase))
        {
            return _formatRegistry.GetByFormatType(ModelFormatType.BedrockGeometry) ?? hint;
        }

        if (hint is not null)
        {
            return hint;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            if (JsonModelFormatSniffer.IsPlainJsonExtension(path) && File.Exists(path))
            {
                var sniffed = JsonModelFormatSniffer.DetectFromFile(path);
                if (sniffed is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
                {
                    return _formatRegistry.GetByFormatType(sniffed);
                }
            }

            var byPath = _formatRegistry.ResolveByFilePath(path);
            if (byPath is not null)
            {
                return byPath;
            }
        }

        string? origExt = scene.Metadata.Source?.OriginalExtension;
        if (!string.IsNullOrWhiteSpace(origExt))
        {
            return _formatRegistry.ResolveByFilePath("model" + origExt);
        }

        return null;
    }

    private FormatCategory ResolveCategoryForScene(Scene3D scene, string? path, IFormatDescriptor? descriptorHint = null)
    {
        if (!string.IsNullOrEmpty(path))
        {
            var report = _fileClassificationService.ClassifyFile(path);
            if (report.Category != FormatCategory.Unknown && report.Confidence != ConfidenceLevel.Ambiguous)
            {
                return report.Category;
            }
        }

        bool hasVoxels = scene.Graph.Nodes.Any(n => n.Object?.VoxelGrids.Count > 0);
        bool hasBones = scene.Skeletons.Count > 0 || scene.Graph.Nodes.Any(n => n.Object?.SkeletonId is not null);
        bool hasMeshes = scene.Graph.Nodes.Any(n => n.Object?.Meshes.Count > 0);

        if (hasBones) return FormatCategory.BedrockGeometry;
        if (hasVoxels)
        {
            bool isVoxelJson =
                descriptorHint?.FormatType == ModelFormatType.VoxelJson ||
                string.Equals(scene.Metadata.Source?.OriginalFormatId, "voxel:json", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(path) &&
                 (path.EndsWith(".voxel.json", StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)));
            return isVoxelJson ? FormatCategory.VoxelModel : FormatCategory.MinecraftSchematic;
        }
        if (hasMeshes) return FormatCategory.PolygonMesh;

        if (descriptorHint is not null)
        {
            return _fileClassificationService.GetCategoryForFormat(descriptorHint.FormatType);
        }

        return FormatCategory.Unknown;
    }

    [RelayCommand]
    public void SelectNode(string? nodeId)
    {
        SelectedNodeId = nodeId;
        _renderService.SelectNode(nodeId);
        Hierarchy.SelectById(nodeId);
        BedrockWorkspace.SelectNodeById(nodeId);

        if (!string.IsNullOrEmpty(nodeId))
        {
            if (Guid.TryParse(nodeId, out var guid))
            {
                _selectionService.Select(guid);
                var usmNode = RawUsmScene?.Graph.FindNode(guid);
                if (usmNode is not null)
                {
                    Inspector.InspectUsmNode(usmNode, RawUsmScene);
                    return;
                }
            }

            if (Scene is not null)
            {
                var rNode = FindNodeRecursive(Scene.RootNodes, nodeId);
                Inspector.InspectNode(rNode, Scene);
            }
        }
        else
        {
            _selectionService.ClearSelection();
            Inspector.Clear();
        }
    }

    [RelayCommand]
    public void SetTool(EditorToolType tool)
    {
        ActiveTool = tool;
        _transformService.ActiveTool = tool;
    }

    [RelayCommand]
    public void ToggleSpace()
    {
        ActiveSpace = ActiveSpace == TransformSpace.World ? TransformSpace.Local : TransformSpace.World;
        _transformService.TransformSpace = ActiveSpace;
        Inspector.ActiveSpace = ActiveSpace;
    }

    [RelayCommand]
    public void ToggleSnapping()
    {
        SnappingEnabled = !SnappingEnabled;
        _transformService.SnappingEnabled = SnappingEnabled;
    }

    [RelayCommand]
    public void Undo()
    {
        _undoRedoService.Undo();
        if (Inspector.ActiveNode is not null)
        {
            Inspector.InspectUsmNode(Inspector.ActiveNode, RawUsmScene);
        }
    }

    [RelayCommand]
    public void Redo()
    {
        _undoRedoService.Redo();
        if (Inspector.ActiveNode is not null)
        {
            Inspector.InspectUsmNode(Inspector.ActiveNode, RawUsmScene);
        }
    }

    [RelayCommand]
    public void FocusSelected()
    {
        // 1. If an individual block is selected
        if (HighlightedBlockCoord.HasValue)
        {
            var blockBounds = Controls.Viewport3DControl.ResolveVoxelWorldBounds(RawUsmScene, HighlightedBlockCoord.Value);
            var center = new System.Numerics.Vector3(
                (float)(blockBounds.X + blockBounds.SizeX * 0.5),
                (float)(blockBounds.Y + blockBounds.SizeY * 0.5),
                (float)(blockBounds.Z + blockBounds.SizeZ * 0.5));
            double maxDim = Math.Max(blockBounds.SizeX, Math.Max(blockBounds.SizeY, blockBounds.SizeZ));
            float radius = Math.Max(1.5f, (float)maxDim * 0.8f);
            Camera.Focus(center, radius);
            return;
        }

        // 2. If a SceneNode / Bedrock cube is selected
        if (!string.IsNullOrEmpty(SelectedNodeId))
        {
            if (Guid.TryParse(SelectedNodeId, out var guid) && RawUsmScene is not null)
            {
                var node = RawUsmScene.Graph.FindNode(guid);
                if (node is not null)
                {
                    if (node.GetWorldBounds() is { IsValid: true } wb)
                    {
                        var center = new System.Numerics.Vector3((float)wb.Center.X, (float)wb.Center.Y, (float)wb.Center.Z);
                        float radius = Math.Max(0.5f, (float)Math.Max(wb.Size.X, Math.Max(wb.Size.Y, wb.Size.Z)) * 0.8f);
                        Camera.Focus(center, radius);
                        return;
                    }

                    var world = node.GetWorldMatrix();
                    var center2 = new System.Numerics.Vector3((float)world.Translation.X, (float)world.Translation.Y, (float)world.Translation.Z);
                    float r = 1.5f;
                    if (node.Object?.Meshes.Count > 0)
                    {
                        var b = node.Object.Meshes[0].Bounds;
                        r = Math.Max(0.5f, (float)(b.Max - b.Min).Length() * 0.5f);
                    }
                    Camera.Focus(center2, r);
                    return;
                }
            }

            if (Scene is not null)
            {
                var rNode = FindNodeRecursive(Scene.RootNodes, SelectedNodeId);
                if (rNode is not null)
                {
                    var center = (rNode.BoundsMin + rNode.BoundsMax) * 0.5f;
                    var size = rNode.BoundsMax - rNode.BoundsMin;
                    float radius = Math.Max(0.5f, Math.Max(size.X, Math.Max(size.Y, size.Z)) * 0.8f);
                    Camera.Focus(center, radius);
                    return;
                }
            }
        }

        // 3. Fallback: focus whole model
        FocusModel();
    }

    [RelayCommand]
    public void FocusModel()
    {
        if (Scene is not null && Scene.BoundsMin != Scene.BoundsMax)
        {
            var min = Scene.BoundsMin;
            var max = Scene.BoundsMax;
            var center = (min + max) * 0.5f;
            float maxDim = Math.Max(max.X - min.X, Math.Max(max.Y - min.Y, max.Z - min.Z));
            Camera.Focus(center, Math.Max(maxDim * 0.8f, 2.0f));
            return;
        }

        if (RawUsmScene?.Graph.Root.GetWorldBounds() is { IsValid: true } b)
        {
            var center = new System.Numerics.Vector3((float)b.Center.X, (float)b.Center.Y, (float)b.Center.Z);
            var size = b.Size;
            float maxDim = (float)Math.Max(size.X, Math.Max(size.Y, size.Z));
            Camera.Focus(center, Math.Max(maxDim * 0.8f, 2.0f));
        }
    }

    [RelayCommand]
    public async Task MoveModelToFloorAsync()
    {
        if (Scene is null || RawUsmScene is null) return;
        float minY = Scene.BoundsMin.Y;
        if (Math.Abs(minY) < 1e-4) return;

        double deltaY = -minY;
        var p = RawUsmScene.Graph.Root.LocalTransform.Position;
        RawUsmScene.Graph.Root.LocalTransform.Position = new Vector3D(p.X, p.Y + deltaY, p.Z);

        await LoadSceneModelAsync(RawUsmScene, LoadedFilePath);
    }

    [RelayCommand]
    public async Task CenterModelAsync()
    {
        if (Scene is null || RawUsmScene is null) return;
        var center = (Scene.BoundsMin + Scene.BoundsMax) * 0.5f;
        if (Math.Abs(center.X) < 1e-4 && Math.Abs(center.Z) < 1e-4) return;

        double deltaX = -center.X;
        double deltaZ = -center.Z;
        var p = RawUsmScene.Graph.Root.LocalTransform.Position;
        RawUsmScene.Graph.Root.LocalTransform.Position = new Vector3D(p.X + deltaX, p.Y, p.Z + deltaZ);

        await LoadSceneModelAsync(RawUsmScene, LoadedFilePath);
    }

    [RelayCommand]
    public async Task ResetModelPositionAsync()
    {
        if (RawUsmScene is null) return;
        RawUsmScene.Graph.Root.LocalTransform = Transform3D.Identity();

        await LoadSceneModelAsync(RawUsmScene, LoadedFilePath);
    }

    [RelayCommand]
    public async Task RotateSelected90Async(string axis)
    {
        if (RawUsmScene is null) return;
        SceneNode? targetNode = null;
        if (!string.IsNullOrEmpty(SelectedNodeId) && Guid.TryParse(SelectedNodeId, out var guid))
        {
            targetNode = RawUsmScene.Graph.FindNode(guid);
        }
        targetNode ??= RawUsmScene.Graph.Root;

        var rotQuat = axis?.ToUpperInvariant() switch
        {
            "X" => QuaternionD.FromAxisAngle(Vector3D.UnitX, MathUtilities.DegreesToRadians(90)),
            "Z" => QuaternionD.FromAxisAngle(Vector3D.UnitZ, MathUtilities.DegreesToRadians(90)),
            _ => QuaternionD.FromAxisAngle(Vector3D.UnitY, MathUtilities.DegreesToRadians(90))
        };

        var pivot = targetNode.GetWorldMatrix().Translation;
        _transformService.Rotate([targetNode], rotQuat, pivot, ActiveSpace);
        await LoadSceneModelAsync(RawUsmScene, LoadedFilePath);
    }

    [RelayCommand]
    public async Task FlipSelectedAsync(string axis)
    {
        if (RawUsmScene is null) return;
        SceneNode? targetNode = null;
        if (!string.IsNullOrEmpty(SelectedNodeId) && Guid.TryParse(SelectedNodeId, out var guid))
        {
            targetNode = RawUsmScene.Graph.FindNode(guid);
        }
        targetNode ??= RawUsmScene.Graph.Root;

        var scale = axis?.ToUpperInvariant() switch
        {
            "X" => new Vector3D(-1, 1, 1),
            "Y" => new Vector3D(1, -1, 1),
            "Z" => new Vector3D(1, 1, -1),
            _ => Vector3D.One
        };

        var pivot = targetNode.GetWorldMatrix().Translation;
        _transformService.Scale([targetNode], scale, pivot);
        await LoadSceneModelAsync(RawUsmScene, LoadedFilePath);
    }

    private void OnHierarchyNodeSelected(object? sender, string? nodeId)
    {
        SelectNode(nodeId);
    }

    private void OnSkeletonBoneSelected(object? sender, string? boneName)
    {
        if (string.IsNullOrEmpty(boneName) || Scene is null)
        {
            Inspector.Clear();
            return;
        }

        var bone = FindBoneRecursive(Scene.Skeletons, boneName);
        Inspector.InspectBone(bone);
    }

    private void OnSettingsChanged(object? sender, RenderSettings settings)
    {
        if (ActiveTab is not null)
        {
            ActiveTab.Settings = settings;
        }
    }

    private void OnSelectionServiceChanged(object? sender, EventArgs e)
    {
        var primary = _selectionService.PrimarySelectedNodeId;
        SelectedNodeId = primary?.ToString();
    }

    private static RenderNode? FindNodeRecursive(IEnumerable<RenderNode> nodes, string id)
    {
        foreach (var n in nodes)
        {
            if (string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase)) return n;
            var c = FindNodeRecursive(n.Children, id);
            if (c is not null) return c;
        }
        return null;
    }

    private static RenderBone? FindBoneRecursive(IEnumerable<RenderBone> bones, string name)
    {
        foreach (var b in bones)
        {
            if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b;
            var c = FindBoneRecursive(b.Children, name);
            if (c is not null) return c;
        }
        return null;
    }
}

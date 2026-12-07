using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NEXUS3D.Rendering.Contracts;
using NEXUS3D.Rendering.Domain;

namespace NEXUS3D.App.ViewModels;

public sealed partial class SceneHierarchyItemViewModel : ObservableObject
{
    public string Id { get; }
    public string? TargetNodeId { get; }
    public bool IsSubmesh { get; }
    public string Name { get; }
    public RenderNodeType NodeType { get; }
    public int TriangleCount { get; }
    public int VoxelCount { get; }
    public ObservableCollection<SceneHierarchyItemViewModel> Children { get; } = [];

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded = true;

    public SceneHierarchyItemViewModel(RenderNode node)
    {
        Id = node.Id;
        TargetNodeId = node.Id;
        IsSubmesh = false;
        Name = node.Name;
        NodeType = node.NodeType;
        TriangleCount = node.Meshes.Sum(m => m.TriangleCount);
        VoxelCount = node.VoxelChunks.Sum(c => c.VoxelCount);

        foreach (var child in node.Children)
        {
            Children.Add(new SceneHierarchyItemViewModel(child));
        }

        if (node.Meshes.Count > 1 && node.Children.Count == 0)
        {
            foreach (var rMesh in node.Meshes)
            {
                Children.Add(new SceneHierarchyItemViewModel(rMesh, node.Id));
            }
        }
    }

    private SceneHierarchyItemViewModel(RenderMesh mesh, string parentNodeId)
    {
        Id = mesh.Id;
        TargetNodeId = parentNodeId;
        IsSubmesh = true;
        Name = mesh.Name;
        NodeType = RenderNodeType.Mesh;
        TriangleCount = mesh.TriangleCount;
        VoxelCount = 0;
    }
}

/// <summary>
/// ViewModel coordinating the scene hierarchy tree view and bidirectional node selection.
/// </summary>
public sealed partial class SceneHierarchyViewModel : ObservableObject
{
    private readonly IRenderService _renderService;

    public ObservableCollection<SceneHierarchyItemViewModel> RootNodes { get; } = [];

    [ObservableProperty]
    private SceneHierarchyItemViewModel? _selectedItem;

    public event EventHandler<string?>? NodeSelected;

    public SceneHierarchyViewModel(IRenderService renderService)
    {
        _renderService = renderService;
    }

    public void LoadScene(RenderScene scene)
    {
        RootNodes.Clear();
        if (scene is null) return;

        foreach (var node in scene.RootNodes)
        {
            RootNodes.Add(new SceneHierarchyItemViewModel(node));
        }
    }

    [RelayCommand]
    public void SelectNode(SceneHierarchyItemViewModel? item)
    {
        ClearSelectionRecursive(RootNodes, except: item);
        if (item is not null && !item.IsSelected)
        {
            item.IsSelected = true;
        }

        SelectedItem = item;
        string? targetId = item?.TargetNodeId ?? item?.Id;
        _renderService.SelectNode(targetId);
        NodeSelected?.Invoke(this, targetId);
    }

    public void SelectById(string? nodeId)
    {
        if (!string.IsNullOrEmpty(nodeId) &&
            SelectedItem is { IsSubmesh: true } activeSubmesh &&
            string.Equals(activeSubmesh.TargetNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
        {
            ClearSelectionRecursive(RootNodes, except: activeSubmesh);
            if (!activeSubmesh.IsSelected)
            {
                activeSubmesh.IsSelected = true;
            }
            return;
        }

        if (string.IsNullOrEmpty(nodeId))
        {
            ClearSelectionRecursive(RootNodes);
            SelectedItem = null;
            return;
        }

        var found = FindAndExpandRecursive(RootNodes, nodeId);
        ClearSelectionRecursive(RootNodes, except: found);
        if (found is not null)
        {
            SelectedItem = found;
            if (!found.IsSelected)
            {
                found.IsSelected = true;
            }
        }
        else
        {
            SelectedItem = null;
        }
    }

    private static void ClearSelectionRecursive(IEnumerable<SceneHierarchyItemViewModel> items, SceneHierarchyItemViewModel? except = null)
    {
        foreach (var item in items)
        {
            if (!ReferenceEquals(item, except) && item.IsSelected)
            {
                item.IsSelected = false;
            }
            ClearSelectionRecursive(item.Children, except);
        }
    }

    private static SceneHierarchyItemViewModel? FindAndExpandRecursive(IEnumerable<SceneHierarchyItemViewModel> items, string id)
    {
        foreach (var item in items)
        {
            if (!item.IsSubmesh && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }

            var childFound = FindAndExpandRecursive(item.Children, id);
            if (childFound is not null)
            {
                item.IsExpanded = true;
                return childFound;
            }
        }

        return null;
    }
}


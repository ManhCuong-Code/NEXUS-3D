using System.IO;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HelixToolkit.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NEXUS3D.App.Bootstrap;
using NEXUS3D.App.Controls;
using NEXUS3D.App.Rendering;
using NEXUS3D.App.ViewModels;
using NEXUS3D.App.Views;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Application.Models;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Materials;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Skeletons;
using NEXUS3D.Domain.Textures;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Editor.Abstractions;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Formats.Schematic.Services;
using NEXUS3D.Rendering.Contracts;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using Vector3D = NEXUS3D.Domain.Mathematics.Vector3D;

namespace NEXUS3D.Integration.Tests;

public sealed class M5EndToEndIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServiceProvider _serviceProvider;

    public M5EndToEndIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NEXUS3D_M5_E2E_{Guid.NewGuid():N}");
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

    private static void EnsureWpfApplicationInitialized()
    {
        if (System.Windows.Application.Current is null)
        {
            try
            {
                var app = new NEXUS3D.App.App();
                app.InitializeComponent();
            }
            catch (InvalidOperationException) when (System.Windows.Application.Current is not null)
            {
                // Another test initialized Application.Current concurrently.
            }
        }
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureWpfApplicationInitialized();
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private static void RunOnStaThreadAsync(Func<Task> asyncAction)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();

            async void Execute()
            {
                try
                {
                    EnsureWpfApplicationInitialized();
                    await asyncAction();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
                finally
                {
                    frame.Continue = false;
                }
            }

            try
            {
                dispatcher.BeginInvoke(Execute);
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private static void PumpDispatcher(FrameworkElement? root = null)
    {
        if (root is not null)
        {
            root.Measure(new Size(1280, 800));
            root.Arrange(new Rect(0, 0, 1280, 800));
            root.UpdateLayout();
        }

        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                yield return typed;
            }
            foreach (var grandChild in FindVisualChildren<T>(child))
            {
                yield return grandChild;
            }
        }
    }

    private static bool ContainsGrassFloor(ModelVisual3D sceneVisual, out double grassY)
    {
        var grassColor = Color.FromRgb(91, 139, 61);
        if (sceneVisual.Content is Model3DGroup group)
        {
            foreach (var geom in group.Children.OfType<GeometryModel3D>())
            {
                if (geom.Material is DiffuseMaterial { Brush: SolidColorBrush brush } &&
                    brush.Color == grassColor &&
                    geom.Geometry is MeshGeometry3D mesh &&
                    mesh.Positions.Count > 0)
                {
                    grassY = mesh.Positions[0].Y;
                    return true;
                }
            }
        }

        grassY = 0;
        return false;
    }

    // =========================================================================
    // UNIT & STA COMPONENT TESTS FOR M2 / M3 / M4 INTEGRATED FIXES
    // =========================================================================

    [Fact]
    public void SceneHierarchyViewModel_SelectById_ClearsPriorSelection_AndRoutesSubmeshTargetNodeId()
    {
        var renderService = _serviceProvider.GetRequiredService<IRenderService>();
        var hierarchy = new SceneHierarchyViewModel(renderService);

        var rScene = new RenderScene { Name = "SubmeshTest" };
        var node1 = new RenderNode { Id = "node-1", Name = "Body" };
        node1.Meshes.Add(new RenderMesh { Id = "sub-1", Name = "Body_Hull" });
        node1.Meshes.Add(new RenderMesh { Id = "sub-2", Name = "Body_Trim" });

        var parent = new RenderNode { Id = "node-parent", Name = "Group" };
        var node2 = new RenderNode { Id = "node-2", Name = "Turret" };
        parent.Children.Add(node2);

        rScene.RootNodes.Add(node1);
        rScene.RootNodes.Add(parent);

        hierarchy.LoadScene(rScene);

        // Submesh entries exist under node1 and carry TargetNodeId == node1.Id
        Assert.Equal(2, hierarchy.RootNodes[0].Children.Count);
        Assert.True(hierarchy.RootNodes[0].Children[0].IsSubmesh);
        Assert.Equal("node-1", hierarchy.RootNodes[0].Children[0].TargetNodeId);

        // Selecting node1 then node2 must clear node1.IsSelected and expand parent
        hierarchy.SelectById("node-1");
        Assert.True(hierarchy.RootNodes[0].IsSelected);

        hierarchy.RootNodes[1].IsExpanded = false;
        hierarchy.SelectById("node-2");
        Assert.False(hierarchy.RootNodes[0].IsSelected);
        Assert.True(hierarchy.RootNodes[1].Children[0].IsSelected);
        Assert.True(hierarchy.RootNodes[1].IsExpanded);

        // SelectById must ignore submesh IDs and clear selection if null
        hierarchy.SelectById("sub-1");
        Assert.Null(hierarchy.SelectedItem);
        Assert.False(hierarchy.RootNodes[1].Children[0].IsSelected);

        // Selecting submesh item via SelectNode must emit TargetNodeId ("node-1")
        string? emittedId = null;
        hierarchy.NodeSelected += (_, id) => emittedId = id;
        hierarchy.SelectNode(hierarchy.RootNodes[0].Children[0]);
        Assert.Equal("node-1", emittedId);
    }

    [Fact]
    public void ObjectInspectorViewModel_InspectUsmNode_ComputesTriangulatedCount_AndFilenameTextureSummary()
    {
        var inspector = _serviceProvider.GetRequiredService<ObjectInspectorViewModel>();
        var scene = new Scene3D { Name = "InspectorScene" };

        var tex = new TextureData("albedo", 16, 16, new TextureReference { RelativePath = "../shared/albedo.png" });
        scene.Textures.Add(tex);

        var mat = new MaterialData("HullMat");
        mat.TextureSlots["Albedo"] = new TextureSlot(tex.Id, "../shared/albedo.png");
        scene.Materials.Add(mat);

        var polyMesh = new MeshData("QuadAndLines", MeshTopology.Polygons)
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(1, 1, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces = [new Face([0, 1, 2, 3], mat.Id)]
        };

        var linesMesh = new MeshData("Wire", MeshTopology.Lines)
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 1, 1)),
                new Vertex(new Vector3D(2, 0, 0))
            ],
            Faces = [new Face([0, 1, 2])]
        };

        var node = new SceneNode("ShipHull", new SceneObject("ShipObj") { Meshes = { polyMesh, linesMesh } });
        scene.Graph.AddNode(scene.Graph.Root, node);

        inspector.InspectUsmNode(node, scene);

        // Quad = 2 triangles, Lines = 0 triangles
        Assert.Equal(2, inspector.TriangleCount);
        Assert.Equal(7, inspector.VertexCount);
        Assert.Equal("HullMat", inspector.MaterialName);
        Assert.Equal("albedo.png", inspector.TextureSummary);
    }

    [Fact]
    public void ViewportViewModel_FocusSelected_UsesTransformedResolveVoxelWorldBounds()
    {
        var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
        var scene = new Scene3D { Name = "TransformedSchem" };
        var grid = new VoxelGrid("Grid")
        {
            Origin = new VoxelPosition(10, 20, 30),
            VoxelSize = new VoxelSize(2.0, 2.0, 2.0)
        };
        var stone = new BlockState("minecraft", "stone");
        int idx = grid.Palette.GetOrAdd(stone);
        grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), idx, stone));

        var node = new SceneNode("SchemNode", new SceneObject("SchemObj") { VoxelGrids = { grid } })
        {
            LocalTransform = new NEXUS3D.Domain.Mathematics.Transform3D(
                new Vector3D(5, 0, -4),
                QuaternionD.Identity,
                Vector3D.One)
        };
        scene.Graph.AddNode(scene.Graph.Root, node);

        viewportVm.RawUsmScene = scene;
        var worldCoord = new VoxelPosition(10, 20, 30);
        viewportVm.HighlightedBlockCoord = worldCoord;

        viewportVm.FocusSelected();

        var expectedBounds = Viewport3DControl.ResolveVoxelWorldBounds(scene, worldCoord);
        var expectedCenter = new Vector3(
            (float)(expectedBounds.X + expectedBounds.SizeX * 0.5),
            (float)(expectedBounds.Y + expectedBounds.SizeY * 0.5),
            (float)(expectedBounds.Z + expectedBounds.SizeZ * 0.5));

        Assert.Equal(expectedCenter.X, viewportVm.Camera.CurrentCamera.Target.X, 3);
        Assert.Equal(expectedCenter.Y, viewportVm.Camera.CurrentCamera.Target.Y, 3);
        Assert.Equal(expectedCenter.Z, viewportVm.Camera.CurrentCamera.Target.Z, 3);
    }

    [Fact]
    public void BlockWorkspaceViewModel_ZeroVoxelReset_SymmetricNullClear_AndFilteredSelectionPreservation()
    {
        RunOnStaThread(() =>
        {
            var vm = new BlockWorkspaceViewModel();
            var listBox = new ListBox
            {
                DataContext = vm
            };
            listBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredIndividualBlocks)));
            listBox.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                new Binding(nameof(BlockWorkspaceViewModel.SelectedIndividualBlock)) { Mode = BindingMode.TwoWay });

            // Build a non-empty schematic scene
            var scene = new Scene3D { Name = "TwoBlocks" };
            var grid = new VoxelGrid("Grid") { Origin = new VoxelPosition(1, 2, 3) };
            var stone = new BlockState("minecraft", "stone");
            var oak = new BlockState("minecraft", "oak_planks");
            grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), grid.Palette.GetOrAdd(stone), stone));
            grid.SetVoxel(new Voxel(new VoxelPosition(1, 0, 0), grid.Palette.GetOrAdd(oak), oak));
            scene.Graph.AddNode(scene.Graph.Root, new SceneNode("S", new SceneObject("O") { VoxelGrids = { grid } }));

            vm.LoadFromScene(scene);
            PumpDispatcher(listBox);

            // 1. Filter out oak_planks, then pick oak_planks via SelectVoxel
            vm.SearchFilter = "stone";
            PumpDispatcher(listBox);

            vm.SelectVoxel(new VoxelPosition(2, 2, 3), "minecraft:oak_planks", "minecraft:oak_planks");
            PumpDispatcher(listBox);

            Assert.Equal(new VoxelPosition(2, 2, 3), vm.SelectedVoxelCoord);
            Assert.Equal("minecraft:oak_planks", vm.SelectedBlockId);
            Assert.Null(vm.SelectedIndividualBlock); // excluded from FilteredIndividualBlocks so ListBox does not coerce-clear _activeIndividualBlock

            // Clearing filter must restore SelectedIndividualBlock & ListBox.SelectedItem
            vm.SearchFilter = string.Empty;
            PumpDispatcher(listBox);
            Assert.NotNull(vm.SelectedIndividualBlock);
            Assert.Equal("minecraft:oak_planks", vm.SelectedIndividualBlock!.BlockId);
            Assert.Same(vm.SelectedIndividualBlock, listBox.SelectedItem);

            // 2. Symmetric null deselection clears both SelectedIndividualBlock and SelectedPaletteItem
            vm.SelectIndividualBlock(null);
            PumpDispatcher(listBox);
            Assert.Null(vm.SelectedIndividualBlock);
            Assert.Null(vm.SelectedPaletteItem);
            Assert.Null(vm.SelectedVoxelCoord);
            Assert.Equal("No block selected", vm.SelectedBlockInfo);

            // 3. Re-select, then load an all-air 0-voxel scene -> must reset Inspector cleanly
            vm.SelectVoxel(new VoxelPosition(1, 2, 3), "minecraft:stone", "minecraft:stone");
            Assert.NotNull(vm.SelectedVoxelCoord);

            var emptyScene = new Scene3D { Name = "AllAir" };
            emptyScene.Graph.AddNode(emptyScene.Graph.Root, new SceneNode("Empty", new SceneObject("EmptyObj") { VoxelGrids = { new VoxelGrid("EmptyGrid") } }));
            vm.LoadFromScene(emptyScene);

            Assert.Equal(0, vm.TotalBlocks);
            Assert.Null(vm.SelectedVoxelCoord);
            Assert.Equal("No block selected", vm.SelectedBlockInfo);
        });
    }

    [Fact]
    public void HelixSceneRenderer_MaterialOpacityTintCache_LinesPoints_AndBoneWorldPivot()
    {
        RunOnStaThread(() =>
        {
            string texPath = Path.Combine(_tempRoot, "transient_test.png");
            File.WriteAllBytes(texPath, CreateMinimalPng());

            using var renderer = new HelixSceneRenderer();
            var rScene = new RenderScene { Name = "RendererAudit" };

            // 1. Untextured glass material: BaseColor.W = 0.45f, Opacity = 0.45f (must NOT square to 0.2025)
            rScene.Materials["glass"] = new RenderMaterial(
                Id: "glass",
                Name: "Glass",
                BaseColor: new Vector4(0.5f, 0.7f, 1.0f, 0.45f),
                SpecularColor: Vector4.Zero,
                Opacity: 0.45f);

            // 2. Textured material with tint + specular + non-null cache
            rScene.Materials["tinted_tex"] = new RenderMaterial(
                Id: "tinted_tex",
                Name: "TintedTex",
                BaseColor: new Vector4(0.5f, 1.0f, 0.5f, 0.8f),
                SpecularColor: new Vector4(0.5f, 0.5f, 0.5f, 1.0f),
                Shininess: 32f,
                Opacity: 0.8f,
                DiffuseTexturePath: texPath);

            // 3. Corrupt texture path first (should NOT poison _textureBrushCache)
            string corruptPath = Path.Combine(_tempRoot, "corrupt_first.png");
            File.WriteAllText(corruptPath, "not-a-png");
            rScene.Materials["corrupt_then_fixed"] = new RenderMaterial(
                Id: "corrupt_then_fixed",
                Name: "CorruptThenFixed",
                BaseColor: Vector4.One,
                SpecularColor: Vector4.Zero,
                Opacity: 1.0f,
                DiffuseTexturePath: corruptPath);

            var node = new RenderNode { Id = "n1", Name = "Node1" };
            node.Meshes.Add(new RenderMesh
            {
                Name = "GlassTri",
                Topology = MeshTopology.Triangles,
                MaterialId = "glass",
                Positions = [new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0)],
                Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                UVs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
                Indices = [0, 1, 2]
            });
            node.Meshes.Add(new RenderMesh
            {
                Name = "TexTri",
                Topology = MeshTopology.Triangles,
                MaterialId = "tinted_tex",
                Positions = [new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0)],
                Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                UVs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
                Indices = [0, 1, 2]
            });
            node.Meshes.Add(new RenderMesh
            {
                Name = "CorruptTri",
                Topology = MeshTopology.Triangles,
                MaterialId = "corrupt_then_fixed",
                Positions = [new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0)],
                Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                UVs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
                Indices = [0, 1, 2]
            });
            node.Meshes.Add(new RenderMesh
            {
                Name = "LinesMesh",
                Topology = MeshTopology.Lines,
                MaterialId = "glass",
                Positions = [new Vector3(0, 0, 0), new Vector3(2, 0, 0)],
                WireframeIndices = [0, 1]
            });
            node.Meshes.Add(new RenderMesh
            {
                Name = "PointsMesh",
                Topology = MeshTopology.Points,
                MaterialId = "glass",
                Positions = [new Vector3(1, 2, 3), new Vector3(4, 5, 6)]
            });
            rScene.RootNodes.Add(node);

            // 4. Bone visual: WorldMatrix already encodes pivot translation (10, 20, 30); must NOT double-add Pivot
            var rootBone = new RenderBone
            {
                Name = "rootBone",
                Pivot = new Vector3(1, 2, 3),
                WorldMatrix = Matrix4x4.CreateTranslation(1, 2, 3)
            };
            var childBone = new RenderBone
            {
                Name = "childBone",
                Pivot = new Vector3(10, 20, 30),
                WorldMatrix = Matrix4x4.CreateTranslation(10, 20, 30)
            };
            rootBone.Children.Add(childBone);
            rScene.Skeletons.Add(rootBone);

            var settings = new RenderSettings(ShowBones: true, ShowTextures: true);
            var rootVisual = renderer.BuildSceneVisual(rScene, settings, out var linesVisual, out _, showGrassGround: false);

            // Verify non-squared alpha on glass (~114-115, NOT 51-52)
            var rootGroup = Assert.IsType<Model3DGroup>(rootVisual.Content);
            var nodeGroup = Assert.IsType<Model3DGroup>(Assert.Single(rootGroup.Children));
            var glassGeom = Assert.IsType<GeometryModel3D>(nodeGroup.Children[0]);
            var glassMatGroup = Assert.IsType<MaterialGroup>(glassGeom.Material);
            var glassDiffuse = Assert.IsType<DiffuseMaterial>(glassMatGroup.Children[0]);
            var glassBrush = Assert.IsType<SolidColorBrush>(glassDiffuse.Brush);
            Assert.InRange(glassBrush.Color.A, (byte)113, (byte)116);

            // Verify textured material has tint + opacity + SpecularMaterial
            var texGeom = Assert.IsType<GeometryModel3D>(nodeGroup.Children[1]);
            var texMatGroup = Assert.IsType<MaterialGroup>(texGeom.Material);
            var texDiffuse = Assert.IsType<DiffuseMaterial>(texMatGroup.Children[0]);
            Assert.IsType<ImageBrush>(texDiffuse.Brush);
            Assert.Equal((byte)204, texDiffuse.Color.A);
            Assert.Contains(texMatGroup.Children, m => m is SpecularMaterial);

            // Verify LinesVisual3D and PointsVisual3D are attached to rootVisual.Children
            Assert.Contains(rootVisual.Children, c => c is LinesVisual3D);
            Assert.Contains(rootVisual.Children, c => c is PointsVisual3D);

            // Verify bone positions are NOT double-pivoted (child is (10,20,30), not (20,40,60))
            Assert.Equal(2, linesVisual.Points.Count);
            Assert.Equal(1, linesVisual.Points[0].X, 3);
            Assert.Equal(2, linesVisual.Points[0].Y, 3);
            Assert.Equal(3, linesVisual.Points[0].Z, 3);
            Assert.Equal(10, linesVisual.Points[1].X, 3);
            Assert.Equal(20, linesVisual.Points[1].Y, 3);
            Assert.Equal(30, linesVisual.Points[1].Z, 3);

            // Replace corrupt file with valid PNG and rebuild -> must succeed because null was NOT cached
            File.WriteAllBytes(corruptPath, CreateMinimalPng());
            var rebuilt = renderer.BuildSceneVisual(rScene, settings, out _, out _, showGrassGround: false);
            var rebuiltGroup = (Model3DGroup)((Model3DGroup)rebuilt.Content).Children[0];
            var fixedGeom = (GeometryModel3D)rebuiltGroup.Children[2];
            var fixedMatGroup = Assert.IsType<MaterialGroup>(fixedGeom.Material);
            var fixedDiffuse = Assert.IsType<DiffuseMaterial>(fixedMatGroup.Children[0]);
            Assert.IsType<ImageBrush>(fixedDiffuse.Brush);
        });
    }

    [Fact]
    public void ViewportWorkspaceView_MeshHierarchyTreeView_ClickingSubmeshAndSwitchingSiblingSubmesh_PreservesSelection()
    {
        RunOnStaThreadAsync(async () =>
        {
            var scene = new Scene3D { Name = "MultiSubmeshShip" };
            var meshA = new MeshData("Hull_Submesh")
            {
                Vertices =
                [
                    new Vertex(new Vector3D(0, 0, 0)),
                    new Vertex(new Vector3D(1, 0, 0)),
                    new Vertex(new Vector3D(0, 1, 0))
                ],
                Faces = [new Face([0, 1, 2])]
            };
            var meshB = new MeshData("Trim_Submesh")
            {
                Vertices =
                [
                    new Vertex(new Vector3D(0, 0, 1)),
                    new Vertex(new Vector3D(1, 0, 1)),
                    new Vertex(new Vector3D(0, 1, 1))
                ],
                Faces = [new Face([0, 1, 2])]
            };

            var shipNode = new SceneNode("ShipBody", new SceneObject("ShipObj") { Meshes = { meshA, meshB } });
            scene.Graph.AddNode(scene.Graph.Root, shipNode);

            var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
            var vpView = new ViewportWorkspaceView { DataContext = viewportVm };

            await viewportVm.LoadSceneModelAsync(
                scene,
                Path.Combine(_tempRoot, "multi_submesh.schem"),
                categoryOverride: FormatCategory.PolygonMesh);
            PumpDispatcher(vpView);

            var parentItem = Assert.Single(viewportVm.Hierarchy.RootNodes);
            Assert.Equal(2, parentItem.Children.Count);
            var submesh1 = parentItem.Children[0];
            var submesh2 = parentItem.Children[1];
            Assert.True(submesh1.IsSubmesh);
            Assert.True(submesh2.IsSubmesh);
            Assert.Equal(parentItem.Id, submesh1.TargetNodeId);
            Assert.Equal(parentItem.Id, submesh2.TargetNodeId);

            var meshPanel = (Grid)vpView.FindName("MeshWorkspacePanel");
            var hierarchyTree = FindVisualChildren<TreeView>(meshPanel).First();
            PumpDispatcher(vpView);

            var parentContainer = Assert.IsType<TreeViewItem>(hierarchyTree.ItemContainerGenerator.ContainerFromItem(parentItem));
            parentContainer.IsExpanded = true;
            PumpDispatcher(vpView);

            var submesh1Container = Assert.IsType<TreeViewItem>(parentContainer.ItemContainerGenerator.ContainerFromItem(submesh1));
            var submesh2Container = Assert.IsType<TreeViewItem>(parentContainer.ItemContainerGenerator.ContainerFromItem(submesh2));

            // 1. Click submesh1 via live WPF TreeViewItem (fires TwoWay IsSelected + SelectedItemChanged -> OnMeshHierarchySelectedItemChanged)
            submesh1Container.IsSelected = true;
            PumpDispatcher(vpView);

            Assert.True(submesh1.IsSelected);
            Assert.True(submesh1Container.IsSelected);
            Assert.False(parentItem.IsSelected);
            Assert.Same(submesh1, viewportVm.Hierarchy.SelectedItem);
            Assert.Same(submesh1, hierarchyTree.SelectedItem);
            Assert.Equal(parentItem.Id, viewportVm.SelectedNodeId);

            // 2. Switch directly to sibling submesh2 under the same parent node
            submesh2Container.IsSelected = true;
            PumpDispatcher(vpView);

            Assert.False(submesh1.IsSelected);
            Assert.True(submesh2.IsSelected);
            Assert.True(submesh2Container.IsSelected);
            Assert.False(parentItem.IsSelected);
            Assert.Same(submesh2, viewportVm.Hierarchy.SelectedItem);
            Assert.Same(submesh2, hierarchyTree.SelectedItem);
            Assert.Equal(parentItem.Id, viewportVm.SelectedNodeId);

            // 3. Click parent node explicitly -> selection transitions cleanly to parent
            parentContainer.IsSelected = true;
            PumpDispatcher(vpView);

            Assert.False(submesh2.IsSelected);
            Assert.True(parentItem.IsSelected);
            Assert.True(parentContainer.IsSelected);
            Assert.Same(parentItem, viewportVm.Hierarchy.SelectedItem);
            Assert.Same(parentItem, hierarchyTree.SelectedItem);
            Assert.Equal(parentItem.Id, viewportVm.SelectedNodeId);
        });
    }

    [Fact]
    public void Viewport3DControl_UpdateNodeVisualTransformRecursive_DoesNotMoveOtherNodesAuxiliaryVisualsOnSharedName()
    {
        RunOnStaThreadAsync(async () =>
        {
            var scene = new Scene3D { Name = "SharedNameAuxScene" };

            var triMesh = new MeshData("Tri", MeshTopology.Triangles)
            {
                Vertices =
                [
                    new Vertex(new Vector3D(0, 0, 0)),
                    new Vertex(new Vector3D(1, 0, 0)),
                    new Vertex(new Vector3D(0, 1, 0))
                ],
                Faces = [new Face([0, 1, 2])]
            };

            var lineMesh = new MeshData("Line", MeshTopology.Lines)
            {
                Vertices =
                [
                    new Vertex(new Vector3D(0, 0, 0)),
                    new Vertex(new Vector3D(0, 2, 0))
                ],
                Faces = [new Face([0, 1])]
            };

            var triNode = new SceneNode("SharedPart", new SceneObject("TriObj") { Meshes = { triMesh } });
            var auxNode = new SceneNode("SharedPart", new SceneObject("LineObj") { Meshes = { lineMesh } });
            scene.Graph.AddNode(scene.Graph.Root, triNode);
            scene.Graph.AddNode(scene.Graph.Root, auxNode);

            var renderService = _serviceProvider.GetRequiredService<IRenderService>();
            var rScene = await renderService.LoadSceneAsync(scene);

            var vpControl = new Viewport3DControl
            {
                RawUsmScene = scene,
                Scene = rScene
            };
            PumpDispatcher(vpControl);

            Assert.True(vpControl.SceneRenderer.NodeVisualGroups.TryGetValue(triNode.Id.ToString(), out var triGroup));
            Assert.True(vpControl.SceneRenderer.NodeAuxiliaryVisuals.TryGetValue(auxNode.Id.ToString(), out var auxVisuals));
            Assert.NotEmpty(auxVisuals);

            // Dragging triNode (triangle-only) must NOT move auxNode's auxiliary visuals despite sharing "SharedPart" name
            triNode.LocalTransform.Position = new Vector3D(15, 0, 0);
            vpControl.UpdateNodeVisualTransformRecursive(triNode);

            var triTransform = Assert.IsType<MatrixTransform3D>(triGroup.Transform);
            Assert.Equal(15.0, triTransform.Matrix.OffsetX, 3);
            foreach (var aux in auxVisuals)
            {
                Assert.Equal(0.0, aux.Transform.Value.OffsetX, 3);
                Assert.Equal(0.0, aux.Transform.Value.OffsetY, 3);
            }

            // Dragging auxNode itself MUST move auxNode's auxiliary visuals by its Id
            auxNode.LocalTransform.Position = new Vector3D(0, 7, 0);
            vpControl.UpdateNodeVisualTransformRecursive(auxNode);
            foreach (var aux in auxVisuals)
            {
                Assert.Equal(7.0, aux.Transform.Value.OffsetY, 3);
            }
        });
    }

    // =========================================================================
    // FULL END-TO-END R6 INTEGRATION SCENARIOS (OPEN FILE -> VIEWPORT PIPELINE)
    // =========================================================================

    [Fact]
    public void E2E_1_Schematic_NonZeroOffset_FileToViewportAndHelixRenderer_NoDoubleOffsetAndGrassOnlyForSchematic()
    {
        RunOnStaThreadAsync(async () =>
        {
            // 1. Export Sponge v2 schematic with non-zero offset (-12, 64, 7)
            var sourceScene = new Scene3D { Name = "OffsetFort" };
            var grid = new VoxelGrid("OffsetGrid")
            {
                Origin = new VoxelPosition(-12, 64, 7),
                VoxelSize = VoxelSize.UnitCube
            };
            var stone = new BlockState("minecraft", "stone");
            var gold = new BlockState("minecraft", "gold_block");
            grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), grid.Palette.GetOrAdd(stone), stone));
            grid.SetVoxel(new Voxel(new VoxelPosition(2, 1, 1), grid.Palette.GetOrAdd(gold), gold));
            sourceScene.Graph.AddNode(sourceScene.Graph.Root, new SceneNode("SchemRoot", new SceneObject("SchemObj") { VoxelGrids = { grid } }));

            string schemPath = Path.Combine(_tempRoot, "offset_fort.schem");
            var exporter = new SchematicFormatExporter();
            await using (var fs = File.Create(schemPath))
            {
                var report = await exporter.ExportSceneAsync(sourceScene, fs);
                Assert.True(report.IsSuccess);
            }

            // 2. Also create a simple OBJ to verify grass disappears on non-schematic tab
            string objPath = Path.Combine(_tempRoot, "plain_box.geo.json");
            await File.WriteAllTextAsync(objPath, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.box","texture_width":16,"texture_height":16},"bones":[{"name":"root","pivot":[0,0,0],"cubes":[{"origin":[0,0,0],"size":[3,2,1],"uv":[0,0]}]}]}]}
            """);

            var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
            var vpView = new ViewportWorkspaceView { DataContext = viewportVm };

            await viewportVm.LoadFileAsync(schemPath);
            PumpDispatcher(vpView);

            Assert.False(viewportVm.HasError, viewportVm.ErrorMessage);
            Assert.NotNull(viewportVm.ActiveTab);
            Assert.Equal(FormatCategory.MinecraftSchematic, viewportVm.ActiveTab!.Category);
            Assert.NotNull(viewportVm.RawUsmScene);
            Assert.NotNull(viewportVm.Scene);

            // User's hunk preserved: schematic node has Identity transform, VoxelGrid has Origin (-12, 64, 7)
            Assert.Equal(Matrix4x4D.Identity, viewportVm.RawUsmScene!.Graph.Root.Children.First().LocalTransform.ToMatrix());
            var loadedGrid = viewportVm.RawUsmScene.Graph.Nodes.SelectMany(n => n.Object?.VoxelGrids ?? []).First();
            Assert.Equal(new VoxelPosition(-12, 64, 7), loadedGrid.Origin);

            // No double-offset: bounds span [-12, -9] x [64, 66] x [7, 9]
            Assert.Equal(new Vector3(-12, 64, 7), viewportVm.Scene!.BoundsMin);
            Assert.Equal(new Vector3(-9, 66, 9), viewportVm.Scene.BoundsMax);
            Assert.Equal(2, viewportVm.BlockWorkspace.TotalBlocks);
            Assert.Contains(viewportVm.BlockWorkspace.AllIndividualBlocks, b => b.Position == new VoxelPosition(-12, 64, 7));
            Assert.Contains(viewportVm.BlockWorkspace.AllIndividualBlocks, b => b.Position == new VoxelPosition(-10, 65, 8));

            // Grass floor rendered for schematic below BoundsMin.Y - 0.04
            using var renderer = new HelixSceneRenderer();
            bool showGrassSchem = Viewport3DControl.ShouldShowGrassGround(viewportVm.RawUsmScene);
            Assert.True(showGrassSchem);
            var schemVisual = renderer.BuildSceneVisual(viewportVm.Scene, viewportVm.Settings.CurrentSettings, out _, out _, showGrassSchem);
            Assert.True(ContainsGrassFloor(schemVisual, out double grassY));
            Assert.Equal(64.0 - 0.04, grassY, 3);

            // Switch to OBJ tab -> grass floor must NOT render
            await viewportVm.LoadFileAsync(objPath);
            PumpDispatcher(vpView);
            Assert.Equal(FormatCategory.BedrockGeometry, viewportVm.ActiveTab!.Category);
            bool showGrassObj = Viewport3DControl.ShouldShowGrassGround(viewportVm.RawUsmScene);
            Assert.False(showGrassObj);
            var objVisual = renderer.BuildSceneVisual(viewportVm.Scene!, viewportVm.Settings.CurrentSettings, out _, out _, showGrassObj);
            Assert.False(ContainsGrassFloor(objVisual, out _));
        });
    }



    [Fact]
    public void E2E_4_Bedrock_MultiCubeChildBonesTwoLevelSkinAndInvalidCube_EndToEnd_RendersValidCubesAndPublishesWarnings()
    {
        RunOnStaThreadAsync(async () =>
        {
            string packRoot = Path.Combine(_tempRoot, "bedrock_pack");
            string modelsDir = Path.Combine(packRoot, "models", "entity");
            string texturesDir = Path.Combine(packRoot, "textures", "entity");
            Directory.CreateDirectory(modelsDir);
            Directory.CreateDirectory(texturesDir);

            string skinPath = Path.Combine(texturesDir, "guardian.png");
            File.WriteAllBytes(skinPath, CreateMinimalPng());

            string geoPath = Path.Combine(modelsDir, "guardian.geo.json");
            const string json = """
            {
              "format_version": "1.16.0",
              "minecraft:geometry": [
                {
                  "description": {
                    "identifier": "geometry.guardian",
                    "texture_width": 64,
                    "texture_height": 64
                  },
                  "bones": [
                    {
                      "name": "root",
                      "pivot": [0, 8, 0],
                      "cubes": [
                        { "origin": [-4, 4, -4], "size": [8, 8, 8], "uv": [0, 0] },
                        { "origin": [0, 0, 0], "size": [-2, 4, 4], "uv": [0, 0] }
                      ]
                    },
                    {
                      "name": "arm",
                      "parent": "root",
                      "pivot": [4, 12, 0],
                      "rotation": [30, 60, 45],
                      "cubes": [
                        { "origin": [4, 8, -2], "size": [4, 6, 4], "uv": [16, 16] },
                        { "origin": [4, 4, -2], "size": [4, 4, 4], "uv": [32, 16] }
                      ]
                    }
                  ]
                }
              ]
            }
            """;
            await File.WriteAllTextAsync(geoPath, json);

            var notifications = _serviceProvider.GetRequiredService<INotificationService>();
            notifications.ClearAll();

            var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
            var vpView = new ViewportWorkspaceView { DataContext = viewportVm };

            await viewportVm.LoadFileAsync(geoPath);
            PumpDispatcher(vpView);

            Assert.False(viewportVm.HasError, viewportVm.ErrorMessage);
            Assert.Equal(FormatCategory.BedrockGeometry, viewportVm.ActiveTab!.Category);
            Assert.NotNull(viewportVm.Scene);

            // 1 mesh per valid cube (3 valid, 1 invalid)
            static int CountMeshes(IEnumerable<RenderNode> nodes) =>
                nodes.Sum(n => n.Meshes.Count + CountMeshes(n.Children));
            Assert.Equal(3, CountMeshes(viewportVm.Scene!.RootNodes));

            // M4 #2: 2-level ../../textures/entity/guardian.png resolved
            Assert.Contains(viewportVm.Scene.Materials.Values,
                m => string.Equals(m.DiffuseTexturePath, Path.GetFullPath(skinPath), StringComparison.OrdinalIgnoreCase));

            // BedrockWorkspace diagnostics & invalid-cube warning
            Assert.Equal(4, viewportVm.BedrockWorkspace.TotalCubes);
            Assert.Equal(3, viewportVm.BedrockWorkspace.ValidCubes);
            Assert.Equal(1, viewportVm.BedrockWorkspace.ErrorCubes);
            Assert.True(viewportVm.BedrockWorkspace.HasInvalidCubeWarning);
            Assert.False(viewportVm.BedrockWorkspace.HasMissingTextureWarning);

            // Shared warning banner + notification
            Assert.True(viewportVm.HasWarning);
            Assert.Contains(notifications.GetNotifications(), n => n.Severity == NotificationSeverity.Warning);

            // No grass floor for Bedrock
            using var renderer = new HelixSceneRenderer();
            bool showGrass = Viewport3DControl.ShouldShowGrassGround(viewportVm.RawUsmScene);
            Assert.False(showGrass);
            var visual = renderer.BuildSceneVisual(viewportVm.Scene, viewportVm.Settings.CurrentSettings, out _, out _, showGrass);
            Assert.False(ContainsGrassFloor(visual, out _));
        });
    }

    [Fact]
    public void E2E_5_FileOpen_MultiDotPlainJsonBedrock_TabWarningSwitch_AndErrorBannerOnFailure()
    {
        RunOnStaThreadAsync(async () =>
        {
            string dir = Path.Combine(_tempRoot, "multidot_tabs");
            Directory.CreateDirectory(dir);

            // 1. Plain .json Bedrock file with >5 KB prefix AND an invalid cube
            string padding = new string('x', 5200);
            string bedrockJsonPath = Path.Combine(dir, "boss.v2.entity.json");
            await File.WriteAllTextAsync(bedrockJsonPath, $$"""
            {
              "format_version": "1.16.0",
              "__pad": "{{padding}}",
              "minecraft:geometry": [
                {
                  "description": { "identifier": "geometry.boss_v2", "texture_width": 64, "texture_height": 64 },
                  "bones": [
                    {
                      "name": "body",
                      "pivot": [0, 0, 0],
                      "cubes": [
                        { "origin": [0, 0, 0], "size": [4, 4, 4], "uv": [0, 0] },
                        { "origin": [0, 0, 0], "size": [-1, 2, 2], "uv": [0, 0] }
                      ]
                    }
                  ]
                }
              ]
            }
            """);

            // 2. Clean OBJ file (multi-dot filename, no warnings)
            string cleanObjPath = Path.Combine(dir, "mesh.v1.geo.json");
            await File.WriteAllTextAsync(cleanObjPath, """
            {"format_version":"1.12.0","minecraft:geometry":[{"description":{"identifier":"geometry.box","texture_width":16,"texture_height":16},"bones":[{"name":"root","pivot":[0,0,0],"cubes":[{"origin":[0,0,0],"size":[3,2,1],"uv":[0,0]}]}]}]}
            """);

            // 3. Corrupted .geo.json file
            string corruptGeoPath = Path.Combine(dir, "corrupted.geo.json");
            await File.WriteAllTextAsync(corruptGeoPath, "{ invalid json");

            var notifications = _serviceProvider.GetRequiredService<INotificationService>();
            notifications.ClearAll();

            var viewportVm = _serviceProvider.GetRequiredService<ViewportViewModel>();
            var vpView = new ViewportWorkspaceView { DataContext = viewportVm };

            // Load Tab 1 (multi-dot plain .json Bedrock with warning)
            await viewportVm.LoadFileAsync(bedrockJsonPath);
            PumpDispatcher(vpView);
            var tab1 = viewportVm.ActiveTab!;
            Assert.Equal(FormatCategory.BedrockGeometry, tab1.Category);
            Assert.True(viewportVm.HasWarning);

            // Load Tab 2 (clean OBJ -> warning clears)
            await viewportVm.LoadFileAsync(cleanObjPath);
            PumpDispatcher(vpView);
            var tab2 = viewportVm.ActiveTab!;
            Assert.Equal(FormatCategory.BedrockGeometry, tab2.Category);
            Assert.False(viewportVm.HasWarning);

            // Switch back to Tab 1 -> warning restores; then dismiss -> stays dismissed across tab switch
            viewportVm.SelectTabCommand.Execute(tab1);
            PumpDispatcher(vpView);
            Assert.True(viewportVm.HasWarning);

            viewportVm.DismissWarningCommand.Execute(null);
            Assert.False(viewportVm.HasWarning);

            viewportVm.SelectTabCommand.Execute(tab2);
            viewportVm.SelectTabCommand.Execute(tab1);
            PumpDispatcher(vpView);
            Assert.False(viewportVm.HasWarning);

            // Load corrupted file -> HasError == true, HasWarning == false, Error notification published
            await viewportVm.LoadFileAsync(corruptGeoPath);
            PumpDispatcher(vpView);
            Assert.True(viewportVm.HasError);
            Assert.False(viewportVm.HasWarning);
            Assert.Contains(notifications.GetNotifications(), n => n.Severity == NotificationSeverity.Error);
        });
    }
}

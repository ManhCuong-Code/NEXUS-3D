using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HelixToolkit.Wpf;
using NEXUS3D.App.Controls;
using NEXUS3D.App.Rendering;
using NEXUS3D.App.ViewModels;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Metadata;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using Vector3D = NEXUS3D.Domain.Mathematics.Vector3D;

namespace NEXUS3D.Integration.Tests;

public sealed class M2BlockWorkspaceAndGrassTests
{
    private static Scene3D CreateOffsetSchematicScene(VoxelPosition origin)
    {
        var scene = new Scene3D { Name = "OffsetSchematic" };
        scene.Metadata.Source = new SourceMetadata
        {
            OriginalFileName = "tower.schem",
            OriginalExtension = ".schem"
        };

        var grid = new VoxelGrid("OffsetGrid")
        {
            Origin = origin,
            VoxelSize = VoxelSize.UnitCube
        };

        var stoneState = new BlockState("minecraft", "stone");
        var bricksState = new BlockState("minecraft", "stone_bricks");
        var glassState = new BlockState("minecraft", "glass");

        int palAir = grid.Palette.GetOrAdd(new BlockState("minecraft", "air"));
        _ = palAir;
        int palStone = grid.Palette.GetOrAdd(stoneState);
        int palBricks = grid.Palette.GetOrAdd(bricksState);
        int palGlass = grid.Palette.GetOrAdd(glassState);

        grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), palStone, stoneState));
        grid.SetVoxel(new Voxel(new VoxelPosition(2, 1, 3), palBricks, bricksState));
        // Voxel with null State to verify grid.Palette fallback
        grid.SetVoxel(new Voxel(new VoxelPosition(1, 2, 0), palGlass, state: null));

        var node = new SceneNode("VoxelRoot", new SceneObject("VoxelObject") { VoxelGrids = { grid } });
        scene.Graph.AddNode(scene.Graph.Root, node);
        return scene;
    }

    [Fact]
    public void BlockWorkspace_WithNonZeroGridOrigin_AlignsItemPositionsEventsAndSelectVoxel()
    {
        var origin = new VoxelPosition(-10, 64, 20);
        var scene = CreateOffsetSchematicScene(origin);
        var vm = new BlockWorkspaceViewModel();

        vm.LoadFromScene(scene);

        Assert.Equal(3, vm.TotalBlocks);
        var bricksItem = vm.AllIndividualBlocks.Single(b => b.BlockId == "minecraft:stone_bricks");
        Assert.Equal(new VoxelPosition(-8, 65, 23), bricksItem.Position);
        Assert.Equal(new VoxelPosition(2, 1, 3), bricksItem.LocalPosition);
        Assert.Equal(origin, bricksItem.GridOrigin);

        var glassItem = vm.AllIndividualBlocks.Single(b => b.BlockId == "minecraft:glass");
        Assert.Equal(new VoxelPosition(-9, 66, 20), glassItem.Position);

        var emittedCoords = new List<VoxelPosition?>();
        var emittedBlockIds = new List<string?>();
        vm.BlockCoordinateSelected += (_, coord) => emittedCoords.Add(coord);
        vm.BlockHighlightRequested += (_, id) => emittedBlockIds.Add(id);

        // Simulate Viewport3DControl picking a voxel in world-origin coordinates
        vm.SelectVoxel(new VoxelPosition(-8, 65, 23), "minecraft:stone_bricks", "minecraft:stone_bricks");

        Assert.Same(bricksItem, vm.SelectedIndividualBlock);
        Assert.Equal(new VoxelPosition(-8, 65, 23), vm.SelectedVoxelCoord);
        Assert.Equal(bricksItem.PaletteIndex, vm.SelectedBlockPaletteIndex);
        Assert.True(bricksItem.PaletteIndex > 0);
        Assert.Single(emittedCoords);
        Assert.Equal(new VoxelPosition(-8, 65, 23), emittedCoords[0]);
        Assert.Equal("minecraft:stone_bricks", emittedBlockIds.Single());

        // Simulate UI ListBox.SelectedItem binding assigning SelectedIndividualBlock directly
        emittedCoords.Clear();
        emittedBlockIds.Clear();
        vm.SelectedIndividualBlock = glassItem;

        Assert.True(glassItem.IsSelected);
        Assert.False(bricksItem.IsSelected);
        Assert.Equal(new VoxelPosition(-9, 66, 20), vm.SelectedVoxelCoord);
        Assert.Single(emittedCoords);
        Assert.Equal(new VoxelPosition(-9, 66, 20), emittedCoords[0]);
        Assert.Equal("minecraft:glass", emittedBlockIds.Single());

        // Simulate UI ListBox.SelectedItem binding assigning SelectedPaletteItem directly
        emittedCoords.Clear();
        emittedBlockIds.Clear();
        var stonePalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:stone");
        vm.SelectedPaletteItem = stonePalette;

        Assert.Null(vm.SelectedVoxelCoord);
        Assert.Single(emittedCoords);
        Assert.Null(emittedCoords[0]);
        Assert.Equal("minecraft:stone", emittedBlockIds.Single());
    }

    [Fact]
    public void HelixSceneRenderer_BuildSceneVisual_GrassGroundRespectsTotalVoxelsAndOffsetBounds()
    {
        var origin = new VoxelPosition(-10, 64, 20);
        var usmScene = CreateOffsetSchematicScene(origin);
        var adapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());
        var renderScene = adapter.Adapt(usmScene, RenderSettings.Default);

        using var renderer = new HelixSceneRenderer();

        // 1. Non-empty schematic with showGrassGround = true -> grass quad sits below BoundsMin.Y - 0.04
        var schemVisual = renderer.BuildSceneVisual(renderScene, RenderSettings.Default, out _, out _, showGrassGround: true);
        var rootGroup = Assert.IsType<Model3DGroup>(schemVisual.Content);
        var grassModels = rootGroup.Children.OfType<GeometryModel3D>().ToList();
        var grassModel = Assert.Single(grassModels);
        var grassGeom = Assert.IsType<MeshGeometry3D>(grassModel.Geometry);

        double expectedY = renderScene.BoundsMin.Y - 0.04;
        Assert.Equal(4, grassGeom.Positions.Count);
        Assert.All(grassGeom.Positions, p => Assert.Equal(expectedY, p.Y, 4));
        Assert.Equal(renderScene.BoundsMin.X - 2.0, grassGeom.Positions[0].X, 4);
        Assert.Equal(renderScene.BoundsMax.X + 2.0, grassGeom.Positions[2].X, 4);
        Assert.Equal(renderScene.BoundsMin.Z - 2.0, grassGeom.Positions[0].Z, 4);
        Assert.Equal(renderScene.BoundsMax.Z + 2.0, grassGeom.Positions[2].Z, 4);
        var mat = Assert.IsType<DiffuseMaterial>(grassModel.Material);
        var brush = Assert.IsType<SolidColorBrush>(mat.Brush);
        Assert.Equal(Color.FromRgb(91, 139, 61), brush.Color);

        // 2. Non-schematic (showGrassGround = false) -> NO grass quad
        var nonSchemVisual = renderer.BuildSceneVisual(renderScene, RenderSettings.Default, out _, out _, showGrassGround: false);
        var nonSchemGroup = Assert.IsType<Model3DGroup>(nonSchemVisual.Content);
        Assert.Empty(nonSchemGroup.Children.OfType<GeometryModel3D>());

        // 3. Empty / all-air schematic (TotalVoxels == 0, even though BoundingBoxCalculator sets [-1..1]) -> NO grass quad
        var emptyScene = new Scene3D { Name = "AllAirSchematic" };
        var emptyGrid = new VoxelGrid("AirOnly");
        emptyScene.Graph.AddNode(emptyScene.Graph.Root, new SceneNode("Root", new SceneObject("Obj") { VoxelGrids = { emptyGrid } }));
        var emptyRenderScene = adapter.Adapt(emptyScene, RenderSettings.Default);
        Assert.Equal(0, emptyRenderScene.TotalVoxels);
        Assert.NotEqual(emptyRenderScene.BoundsMin, emptyRenderScene.BoundsMax);

        var emptyVisual = renderer.BuildSceneVisual(emptyRenderScene, RenderSettings.Default, out _, out _, showGrassGround: true);
        var emptyGroup = Assert.IsType<Model3DGroup>(emptyVisual.Content);
        Assert.Empty(emptyGroup.Children.OfType<GeometryModel3D>());
    }

    [Theory]
    [InlineData(".schem", true)]
    [InlineData(".SCHEM", true)]
    [InlineData(".schematic", true)]
    [InlineData(".unsupported", false)]
    [InlineData(".geo.json", false)]
    [InlineData(".json", false)]
    [InlineData(null, false)]
    public void Viewport3DControl_ShouldShowGrassGround_MatchesOnlySchematicExtensions(string? extension, bool expected)
    {
        var scene = extension is null
            ? null
            : new Scene3D
            {
                Metadata = { Source = new SourceMetadata { OriginalExtension = extension } }
            };

        Assert.Equal(expected, Viewport3DControl.ShouldShowGrassGround(scene));
    }

    [Fact]
    public void Viewport3DControl_ToWpfMatrixTransform_TransposesColumnVectorTranslationAndRotation()
    {
        var world = Matrix4x4D.CreateTRS(
            new Vector3D(10, 20, 30),
            QuaternionD.FromAxisAngle(Vector3D.UnitZ, Math.PI / 2.0),
            Vector3D.One);

        var transform = Viewport3DControl.ToWpfMatrixTransform(world);
        var m = transform.Matrix;

        Assert.Equal(10.0, m.OffsetX, 4);
        Assert.Equal(20.0, m.OffsetY, 4);
        Assert.Equal(30.0, m.OffsetZ, 4);
        Assert.Equal(0.0, m.M14, 4);
        Assert.Equal(0.0, m.M24, 4);
        Assert.Equal(0.0, m.M34, 4);

        var wpfPt = m.Transform(new Point3D(1, 0, 0));
        var usmPt = world.TransformPoint(new Vector3D(1, 0, 0));
        Assert.Equal(usmPt.X, wpfPt.X, 4);
        Assert.Equal(usmPt.Y, wpfPt.Y, 4);
        Assert.Equal(usmPt.Z, wpfPt.Z, 4);
    }

    [Fact]
    public void Viewport3DControl_ComputeWorldBlockBounds_AppliesOriginVoxelSizeAndNodeTransform()
    {
        var scene = CreateOffsetSchematicScene(new VoxelPosition(-10, 64, 20));
        var node = scene.Graph.Root.Children.First();
        var grid = node.Object!.VoxelGrids[0];
        grid.VoxelSize = new VoxelSize(2.0, 0.5, 1.0);
        node.LocalTransform = new NEXUS3D.Domain.Mathematics.Transform3D(
            new Vector3D(100, -10, 5),
            QuaternionD.Identity,
            Vector3D.One);

        // Local voxel (2, 1, 3) + Origin (-10, 64, 20) = worldCoord (-8, 65, 23)
        // Scaled by (2.0, 0.5, 1.0) -> [-16..-14, 32.5..33.0, 23..24]
        // Translated by (100, -10, 5) -> [84..86, 22.5..23.0, 28..29]
        var rect = Viewport3DControl.ResolveVoxelWorldBounds(scene, new VoxelPosition(-8, 65, 23));

        Assert.Equal(84.0, rect.X, 4);
        Assert.Equal(22.5, rect.Y, 4);
        Assert.Equal(28.0, rect.Z, 4);
        Assert.Equal(2.0, rect.SizeX, 4);
        Assert.Equal(0.5, rect.SizeY, 4);
        Assert.Equal(1.0, rect.SizeZ, 4);
    }

    [Fact]
    public void Viewport3DControl_ComputePaletteHighlightBounds_UsesPaletteFallbackExactMatchAndNodeTransform()
    {
        var scene = CreateOffsetSchematicScene(new VoxelPosition(10, 20, 30));
        var node = scene.Graph.Root.Children.First();
        node.LocalTransform = new NEXUS3D.Domain.Mathematics.Transform3D(
            new Vector3D(5, 0, -5),
            QuaternionD.Identity,
            Vector3D.One);

        // "minecraft:stone" must match ONLY (0,0,0)+Origin = (10,20,30) -> translated (15,20,25), NOT "minecraft:stone_bricks"!
        var stoneRect = Viewport3DControl.ComputePaletteHighlightBounds(scene, "minecraft:stone");
        Assert.NotNull(stoneRect);
        Assert.Equal(15.0, stoneRect.Value.X, 4);
        Assert.Equal(20.0, stoneRect.Value.Y, 4);
        Assert.Equal(25.0, stoneRect.Value.Z, 4);
        Assert.Equal(1.0, stoneRect.Value.SizeX, 4);
        Assert.Equal(1.0, stoneRect.Value.SizeY, 4);
        Assert.Equal(1.0, stoneRect.Value.SizeZ, 4);

        // "minecraft:glass" had voxel.State == null -> resolved via grid.Palette fallback!
        var glassRect = Viewport3DControl.ComputePaletteHighlightBounds(scene, "minecraft:glass");
        Assert.NotNull(glassRect);
        Assert.Equal(16.0, glassRect.Value.X, 4);
        Assert.Equal(22.0, glassRect.Value.Y, 4);
        Assert.Equal(25.0, glassRect.Value.Z, 4);
    }

    [Fact]
    public void BlockWorkspace_LiveWpfListBoxTwoWayBinding_PreservesSelectionAcrossSearchFilterAndGroupByType()
    {
        RunOnStaThread(() =>
        {
            var origin = new VoxelPosition(-15, 64, 22);
            var scene = CreateOffsetSchematicScene(origin);
            var vm = new BlockWorkspaceViewModel();
            vm.LoadFromScene(scene);

            var paletteListBox = new ListBox { DataContext = vm };
            paletteListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredPaletteItems)));
            paletteListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedPaletteItem)));

            var blocksListBox = new ListBox { DataContext = vm };
            VirtualizingPanel.SetIsVirtualizing(blocksListBox, true);
            VirtualizingPanel.SetVirtualizationMode(blocksListBox, VirtualizationMode.Recycling);
            blocksListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredIndividualBlocks)));
            blocksListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedIndividualBlock)));

            var host = new Grid();
            host.Children.Add(paletteListBox);
            host.Children.Add(blocksListBox);
            host.Measure(new Size(400, 400));
            host.Arrange(new Rect(0, 0, 400, 400));
            host.UpdateLayout();
            PumpDispatcher();

            var bricks = vm.AllIndividualBlocks.Single(b => b.BlockId == "minecraft:stone_bricks");
            var bricksPalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:stone_bricks");
            var targetCoord = new VoxelPosition(-13, 65, 25);

            vm.SelectVoxel(targetCoord, "minecraft:stone_bricks", "minecraft:stone_bricks");
            PumpDispatcher();

            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
            Assert.Same(bricksPalette, vm.SelectedPaletteItem);
            Assert.Same(bricksPalette, paletteListBox.SelectedItem);
            Assert.Equal(targetCoord, vm.SelectedVoxelCoord);

            var coordEvents = new List<VoxelPosition?>();
            var highlightEvents = new List<string?>();
            var individualEvents = new List<IndividualBlockItemViewModel?>();
            vm.BlockCoordinateSelected += (_, c) => coordEvents.Add(c);
            vm.BlockHighlightRequested += (_, id) => highlightEvents.Add(id);
            vm.IndividualBlockSelected += (_, item) => individualEvents.Add(item);

            // 1. SearchFilter still matching selected item must preserve selection without spurious null events
            vm.SearchFilter = "stone";
            PumpDispatcher();

            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
            Assert.Same(bricksPalette, vm.SelectedPaletteItem);
            Assert.Same(bricksPalette, paletteListBox.SelectedItem);
            Assert.Equal(targetCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // 2. GroupByType toggle must preserve selection without spurious null events
            vm.GroupByType = true;
            PumpDispatcher();

            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
            Assert.Same(bricksPalette, vm.SelectedPaletteItem);
            Assert.Same(bricksPalette, paletteListBox.SelectedItem);
            Assert.Equal(targetCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // 3. Filtering out the selected item must not emit spurious null deselection events or wipe SelectedVoxelCoord
            vm.SearchFilter = "glass";
            PumpDispatcher();

            Assert.Equal(targetCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // 4. Palette-only selection preserved when filtering matches
            vm.SearchFilter = string.Empty;
            vm.GroupByType = false;
            PumpDispatcher();

            var stonePalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:stone");
            vm.SelectBlock(stonePalette);
            PumpDispatcher();
            coordEvents.Clear();
            highlightEvents.Clear();
            individualEvents.Clear();

            vm.SearchFilter = "stone";
            PumpDispatcher();

            Assert.Same(stonePalette, vm.SelectedPaletteItem);
            Assert.Same(stonePalette, paletteListBox.SelectedItem);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);
        });
    }

    [Fact]
    public void BlockWorkspace_LiveWpfListBoxTwoWayBinding_RestoresSelectionAfterFilterOutAndClear()
    {
        RunOnStaThread(() =>
        {
            var scene = new Scene3D { Name = "FilterOutRestoreSchematic" };
            scene.Metadata.Source = new SourceMetadata
            {
                OriginalFileName = "restore.schem",
                OriginalExtension = ".schem"
            };

            var grid = new VoxelGrid("Main")
            {
                Origin = new VoxelPosition(-15, 64, 22),
                VoxelSize = VoxelSize.UnitCube
            };

            var stoneState = new BlockState("minecraft", "stone");
            var bricksState = new BlockState("minecraft", "stone_bricks");
            var planksState = new BlockState("minecraft", "oak_planks");
            var glassState = new BlockState("minecraft", "glass");

            int palStone = grid.Palette.GetOrAdd(stoneState);
            int palBricks = grid.Palette.GetOrAdd(bricksState);
            int palPlanks = grid.Palette.GetOrAdd(planksState);
            int palGlass = grid.Palette.GetOrAdd(glassState);

            grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), palStone, stoneState));
            grid.SetVoxel(new Voxel(new VoxelPosition(2, 1, 3), palBricks, bricksState));
            grid.SetVoxel(new Voxel(new VoxelPosition(1, 0, 1), palPlanks, planksState));
            grid.SetVoxel(new Voxel(new VoxelPosition(1, 2, 0), palGlass, glassState));

            scene.Graph.AddNode(scene.Graph.Root, new SceneNode("VoxelRoot", new SceneObject("Obj") { VoxelGrids = { grid } }));

            var vm = new BlockWorkspaceViewModel();
            vm.LoadFromScene(scene);

            var paletteListBox = new ListBox { DataContext = vm };
            paletteListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredPaletteItems)));
            paletteListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedPaletteItem)));

            var blocksListBox = new ListBox { DataContext = vm };
            VirtualizingPanel.SetIsVirtualizing(blocksListBox, true);
            VirtualizingPanel.SetVirtualizationMode(blocksListBox, VirtualizationMode.Recycling);
            blocksListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredIndividualBlocks)));
            blocksListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedIndividualBlock)));

            var host = new Grid();
            host.Children.Add(paletteListBox);
            host.Children.Add(blocksListBox);
            host.Measure(new Size(400, 400));
            host.Arrange(new Rect(0, 0, 400, 400));
            host.UpdateLayout();
            PumpDispatcher();

            var coordEvents = new List<VoxelPosition?>();
            var highlightEvents = new List<string?>();
            var individualEvents = new List<IndividualBlockItemViewModel?>();
            vm.BlockCoordinateSelected += (_, c) => coordEvents.Add(c);
            vm.BlockHighlightRequested += (_, id) => highlightEvents.Add(id);
            vm.IndividualBlockSelected += (_, item) => individualEvents.Add(item);

            // Probe 3.3b: Palette selection -> filter out ("stone") -> clear ("") -> restores oak_planks
            var oakPlanksPalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:oak_planks");
            vm.SelectBlock(oakPlanksPalette);
            PumpDispatcher();
            coordEvents.Clear();
            highlightEvents.Clear();
            individualEvents.Clear();

            vm.SearchFilter = "stone";
            PumpDispatcher();

            Assert.Null(vm.SelectedPaletteItem);
            Assert.Null(paletteListBox.SelectedItem);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            vm.SearchFilter = string.Empty;
            PumpDispatcher();

            Assert.Same(oakPlanksPalette, vm.SelectedPaletteItem);
            Assert.Same(oakPlanksPalette, paletteListBox.SelectedItem);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // Probes 3.3c & 1.7d: Individual block selection -> filter out ("glass") -> clear ("") -> restores all selection state
            var bricks = vm.AllIndividualBlocks.Single(b => b.BlockId == "minecraft:stone_bricks");
            var bricksPalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:stone_bricks");
            var bricksCoord = new VoxelPosition(-13, 65, 25);

            vm.SelectVoxel(bricksCoord, "minecraft:stone_bricks", "minecraft:stone_bricks");
            PumpDispatcher();
            coordEvents.Clear();
            highlightEvents.Clear();
            individualEvents.Clear();

            vm.SearchFilter = "glass";
            PumpDispatcher();

            Assert.Null(vm.SelectedIndividualBlock);
            Assert.Null(blocksListBox.SelectedItem);
            Assert.Null(vm.SelectedPaletteItem);
            Assert.Null(paletteListBox.SelectedItem);
            Assert.Equal(bricksCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            vm.SearchFilter = string.Empty;
            PumpDispatcher();

            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
            Assert.Same(bricksPalette, vm.SelectedPaletteItem);
            Assert.Same(bricksPalette, paletteListBox.SelectedItem);
            Assert.Equal(bricksCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // Probe 3.3d: SelectedGroupType Translucent -> All restores opaque individual block & palette selection
            vm.SelectedGroupType = "Translucent";
            PumpDispatcher();

            Assert.Empty(vm.FilteredIndividualBlocks);
            Assert.Empty(vm.FilteredPaletteItems);
            Assert.Null(vm.SelectedIndividualBlock);
            Assert.Null(blocksListBox.SelectedItem);
            Assert.Equal(bricksCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            vm.SelectedGroupType = "All";
            PumpDispatcher();

            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
            Assert.Same(bricksPalette, vm.SelectedPaletteItem);
            Assert.Same(bricksPalette, paletteListBox.SelectedItem);
            Assert.Equal(bricksCoord, vm.SelectedVoxelCoord);
            Assert.True(bricks.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // Null / whitespace SelectedGroupType treated safely as All
            vm.SelectedGroupType = "   ";
            PumpDispatcher();
            Assert.Equal(4, vm.FilteredIndividualBlocks.Count);
            Assert.Equal(4, vm.FilteredPaletteItems.Count);
            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);

            vm.SelectedGroupType = null!;
            PumpDispatcher();
            Assert.Equal(4, vm.FilteredIndividualBlocks.Count);
            Assert.Equal(4, vm.FilteredPaletteItems.Count);
            Assert.Same(bricks, vm.SelectedIndividualBlock);
            Assert.Same(bricks, blocksListBox.SelectedItem);
        });
    }

    [Fact]
    public void BlockWorkspace_LiveWpfListBoxTwoWayBinding_10kDisplayCap_RestoresSelectedItemOnReSearch()
    {
        RunOnStaThread(() =>
        {
            var scene = new Scene3D { Name = "Large12kSchematic" };
            scene.Metadata.Source = new SourceMetadata
            {
                OriginalFileName = "large.schem",
                OriginalExtension = ".schem"
            };

            var grid = new VoxelGrid("LargeGrid")
            {
                Origin = new VoxelPosition(10, 20, 5),
                VoxelSize = VoxelSize.UnitCube
            };

            var stoneState = new BlockState("minecraft", "stone");
            var diamondState = new BlockState("minecraft", "diamond_block");
            int palStone = grid.Palette.GetOrAdd(stoneState);
            int palDiamond = grid.Palette.GetOrAdd(diamondState);

            // 10,500 stone followed by 1,500 diamond_block = 12,000 voxels total
            for (int i = 0; i < 10_500; i++)
            {
                int x = i % 100;
                int z = (i / 100) % 105;
                grid.SetVoxel(new Voxel(new VoxelPosition(x, 0, z), palStone, stoneState));
            }

            for (int i = 0; i < 1_500; i++)
            {
                int x = i % 100;
                int z = i / 100;
                grid.SetVoxel(new Voxel(new VoxelPosition(x, 1, z), palDiamond, diamondState));
            }

            scene.Graph.AddNode(scene.Graph.Root, new SceneNode("VoxelRoot", new SceneObject("Obj") { VoxelGrids = { grid } }));

            var vm = new BlockWorkspaceViewModel();
            vm.LoadFromScene(scene);

            var paletteListBox = new ListBox { DataContext = vm };
            paletteListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredPaletteItems)));
            paletteListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedPaletteItem)));

            var blocksListBox = new ListBox { DataContext = vm };
            VirtualizingPanel.SetIsVirtualizing(blocksListBox, true);
            VirtualizingPanel.SetVirtualizationMode(blocksListBox, VirtualizationMode.Recycling);
            blocksListBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(BlockWorkspaceViewModel.FilteredIndividualBlocks)));
            blocksListBox.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(BlockWorkspaceViewModel.SelectedIndividualBlock)));

            var host = new Grid();
            host.Children.Add(paletteListBox);
            host.Children.Add(blocksListBox);
            host.Measure(new Size(400, 400));
            host.Arrange(new Rect(0, 0, 400, 400));
            host.UpdateLayout();
            PumpDispatcher();

            vm.SearchFilter = "diamond";
            PumpDispatcher();

            Assert.Equal(1_500, vm.FilteredIndividualBlocks.Count);
            var targetDiamond = vm.FilteredIndividualBlocks[42];
            var diamondPalette = vm.PaletteItems.Single(p => p.BlockId == "minecraft:diamond_block");

            vm.SelectIndividualBlock(targetDiamond);
            PumpDispatcher();

            Assert.Same(targetDiamond, vm.SelectedIndividualBlock);
            Assert.Same(targetDiamond, blocksListBox.SelectedItem);
            Assert.Same(diamondPalette, vm.SelectedPaletteItem);
            Assert.Same(diamondPalette, paletteListBox.SelectedItem);

            var coordEvents = new List<VoxelPosition?>();
            var highlightEvents = new List<string?>();
            var individualEvents = new List<IndividualBlockItemViewModel?>();
            vm.BlockCoordinateSelected += (_, c) => coordEvents.Add(c);
            vm.BlockHighlightRequested += (_, id) => highlightEvents.Add(id);
            vm.IndividualBlockSelected += (_, item) => individualEvents.Add(item);

            // Clearing filter triggers 10k cap, pushing diamond outside FilteredIndividualBlocks
            vm.SearchFilter = string.Empty;
            PumpDispatcher();

            Assert.Equal(10_000, vm.FilteredIndividualBlocks.Count);
            Assert.Null(vm.SelectedIndividualBlock);
            Assert.Null(blocksListBox.SelectedItem);
            Assert.Same(diamondPalette, vm.SelectedPaletteItem);
            Assert.Same(diamondPalette, paletteListBox.SelectedItem);
            Assert.Equal(targetDiamond.Position, vm.SelectedVoxelCoord);
            Assert.True(targetDiamond.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);

            // Re-searching "diamond" restores SelectedIndividualBlock and ListBox.SelectedItem
            vm.SearchFilter = "diamond";
            PumpDispatcher();

            Assert.Same(targetDiamond, vm.SelectedIndividualBlock);
            Assert.Same(targetDiamond, blocksListBox.SelectedItem);
            Assert.Same(diamondPalette, vm.SelectedPaletteItem);
            Assert.Same(diamondPalette, paletteListBox.SelectedItem);
            Assert.Equal(targetDiamond.Position, vm.SelectedVoxelCoord);
            Assert.True(targetDiamond.IsSelected);
            Assert.Empty(coordEvents);
            Assert.Empty(highlightEvents);
            Assert.Empty(individualEvents);
        });
    }

    [Fact]
    public void Viewport3DControl_RebuildSceneVisuals_PreservesHighlightsAcrossRawUsmUpdateAndClearsOnNullScene()
    {
        RunOnStaThread(() =>
        {
            var adapter = new SceneRenderAdapter(new MaterialRenderAdapter(new TextureLoader()), new BoundingBoxCalculator());

            var origin1 = new VoxelPosition(-10, 64, 20);
            var usmScene1 = CreateOffsetSchematicScene(origin1);
            var renderScene1 = adapter.Adapt(usmScene1, RenderSettings.Default);

            var origin2 = new VoxelPosition(5, 70, -8);
            var usmScene2 = CreateOffsetSchematicScene(origin2);
            var renderScene2 = adapter.Adapt(usmScene2, RenderSettings.Default);

            var control = new Viewport3DControl();
            var helixViewport = ((Grid)control.Content).Children.OfType<HelixViewport3D>().Single();

            // Verify BindsTwoWayByDefault on HighlightedBlockCoordProperty
            var coordVm = new BlockWorkspaceViewModel();
            coordVm.LoadFromScene(usmScene1);
            control.SetBinding(
                Viewport3DControl.HighlightedBlockCoordProperty,
                new Binding(nameof(BlockWorkspaceViewModel.SelectedVoxelCoord)) { Source = coordVm });
            Assert.NotNull(BindingOperations.GetBindingExpression(control, Viewport3DControl.HighlightedBlockCoordProperty));

            control.Scene = renderScene1;
            control.RawUsmScene = usmScene1;
            control.HighlightedBlockCoord = new VoxelPosition(-8, 65, 23);
            control.HighlightedBlockId = "minecraft:stone";
            PumpDispatcher();

            var blockWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.LimeGreen);
            var paletteWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.Cyan);

            Assert.NotNull(blockWire);
            Assert.NotNull(paletteWire);
            Assert.Equal(-8.0, blockWire.BoundingBox.X, 4);
            Assert.Equal(65.0, blockWire.BoundingBox.Y, 4);
            Assert.Equal(23.0, blockWire.BoundingBox.Z, 4);
            Assert.Equal(-10.0, paletteWire.BoundingBox.X, 4);
            Assert.Equal(64.0, paletteWire.BoundingBox.Y, 4);
            Assert.Equal(20.0, paletteWire.BoundingBox.Z, 4);
            Assert.True(ContainsGrassFloor(helixViewport, out _));

            // Update Scene & RawUsmScene while keeping same HighlightedBlockCoord (simulating tab switch / OnRawUsmSceneChanged)
            control.Scene = renderScene2;
            control.RawUsmScene = usmScene2;
            PumpDispatcher();

            blockWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.LimeGreen);
            paletteWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.Cyan);

            Assert.NotNull(blockWire);
            Assert.NotNull(paletteWire);
            Assert.Equal(5.0, paletteWire.BoundingBox.X, 4);
            Assert.Equal(70.0, paletteWire.BoundingBox.Y, 4);
            Assert.Equal(-8.0, paletteWire.BoundingBox.Z, 4);
            Assert.True(ContainsGrassFloor(helixViewport, out double grassY));
            Assert.Equal(renderScene2.BoundsMin.Y - 0.04, grassY, 4);

            // Also verify OnRawUsmSceneChanged alone preserves both highlights when RawUsmScene updates after Scene + HighlightedBlockCoord
            var origin3 = new VoxelPosition(12, 80, -3);
            var usmScene3 = CreateOffsetSchematicScene(origin3);
            control.HighlightedBlockCoord = new VoxelPosition(14, 81, 0);
            control.RawUsmScene = usmScene3;
            PumpDispatcher();

            blockWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.LimeGreen);
            paletteWire = helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.Cyan);

            Assert.NotNull(blockWire);
            Assert.NotNull(paletteWire);
            Assert.Equal(14.0, blockWire.BoundingBox.X, 4);
            Assert.Equal(81.0, blockWire.BoundingBox.Y, 4);
            Assert.Equal(0.0, blockWire.BoundingBox.Z, 4);
            Assert.Equal(12.0, paletteWire.BoundingBox.X, 4);
            Assert.Equal(80.0, paletteWire.BoundingBox.Y, 4);
            Assert.Equal(-3.0, paletteWire.BoundingBox.Z, 4);

            // Clearing Scene = null must remove BOTH block and palette highlight visuals even if RawUsmScene/HighlightedBlockId remain set
            control.Scene = null;
            PumpDispatcher();

            Assert.Null(helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.LimeGreen));
            Assert.Null(helixViewport.Children
                .OfType<BoundingBoxWireFrameVisual3D>()
                .FirstOrDefault(v => v.Color == Colors.Cyan));
        });
    }

    private static bool ContainsGrassFloor(HelixViewport3D viewport, out double grassY)
    {
        var grassColor = Color.FromRgb(91, 139, 61);
        foreach (var modelVisual in viewport.Children.OfType<ModelVisual3D>())
        {
            if (modelVisual.Content is Model3DGroup group)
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
        }

        grassY = 0;
        return false;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? staException = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }

    private static void PumpDispatcher()
    {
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
}

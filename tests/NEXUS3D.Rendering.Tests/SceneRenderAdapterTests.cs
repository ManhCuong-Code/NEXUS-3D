using System.Numerics;
using NEXUS3D.Domain.Materials;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Skeletons;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Rendering.Domain;
using NEXUS3D.Rendering.Services;
using Xunit;

namespace NEXUS3D.Rendering.Tests;

public sealed class SceneRenderAdapterTests
{
    private readonly SceneRenderAdapter _adapter;

    public SceneRenderAdapterTests()
    {
        var boundsCalc = new BoundingBoxCalculator();
        var texLoader = new TextureLoader();
        var matAdapter = new MaterialRenderAdapter(texLoader);

        _adapter = new SceneRenderAdapter(matAdapter, boundsCalc);
    }

    [Fact]
    public void Adapt_EmptyScene_ReturnsValidEmptyRenderScene()
    {
        var scene = new Scene3D { Name = "Empty" };

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        Assert.NotNull(renderScene);
        Assert.Equal("Empty", renderScene.Name);
        Assert.Equal(0, renderScene.TotalTriangles);
        Assert.Equal(0, renderScene.TotalVertices);
        Assert.Equal(0, renderScene.TotalVoxels);
    }

    [Fact]
    public void Adapt_SceneWithMesh_GeneratesRenderMeshAndBounds()
    {
        var scene = new Scene3D { Name = "MeshScene" };
        var node = new SceneNode("Node1");
        var mesh = new MeshData
        {
            Name = "CubeMesh",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces = [new Face([0, 1, 2])]
        };
        var sceneObj = new SceneObject("MeshObj");
        sceneObj.Meshes.Add(mesh);
        node.Object = sceneObj;
        scene.Graph.Root.AddChild(node);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        Assert.Equal(1, renderScene.TotalTriangles);
        Assert.Equal(3, renderScene.TotalVertices);
        Assert.NotEmpty(renderScene.RootNodes);
        Assert.NotEmpty(renderScene.RootNodes[0].Meshes);
    }

    [Fact]
    public void Adapt_SceneWithVoxels_GeneratesRenderVoxelChunks()
    {
        var scene = new Scene3D { Name = "VoxelScene" };
        var node = new SceneNode("VoxelNode");
        var grid = new VoxelGrid();
        grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), 1, new BlockState("minecraft", "stone")));
        var sceneObj = new SceneObject("VoxelObj");
        sceneObj.VoxelGrids.Add(grid);
        node.Object = sceneObj;
        scene.Graph.Root.AddChild(node);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        Assert.Equal(1, renderScene.TotalVoxels);
        Assert.NotEmpty(renderScene.RootNodes[0].VoxelChunks);
    }

    [Fact]
    public void Adapt_SceneWithSkeleton_ExtractsBones()
    {
        var scene = new Scene3D { Name = "SkelScene" };
        var skeleton = new SkeletonData("Biped");
        var rootBone = new BoneData("root");
        var childBone = new BoneData("head", rootBone.Id) { Pivot = new Vector3D(0, 10, 0) };
        skeleton.Bones.Add(rootBone);
        skeleton.Bones.Add(childBone);
        scene.Skeletons.Add(skeleton);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        Assert.Single(renderScene.Skeletons);
        Assert.Equal("root", renderScene.Skeletons[0].Name);
        Assert.Single(renderScene.Skeletons[0].Children);
        Assert.Equal("head", renderScene.Skeletons[0].Children[0].Name);
    }

    [Fact]
    public void Adapt_NodeWithTranslationAndRotation_TransposesToRowVectorNumericsMatrix()
    {
        var scene = new Scene3D { Name = "TransposedNode" };
        var node = new SceneNode("RotatedMoved")
        {
            LocalTransform = new Transform3D(
                new Vector3D(10, 20, 30),
                QuaternionD.FromAxisAngle(Vector3D.UnitZ, Math.PI / 2.0),
                Vector3D.One)
        };
        var mesh = new MeshData
        {
            Name = "Tri",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces = [new Face([0, 1, 2])]
        };
        var obj = new SceneObject("Obj");
        obj.Meshes.Add(mesh);
        node.Object = obj;
        scene.Graph.Root.AddChild(node);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);
        var rNode = Assert.Single(renderScene.RootNodes);

        Assert.Equal(new Vector3(10, 20, 30), rNode.WorldTransform.Translation);
        Assert.Equal(0f, rNode.WorldTransform.M14, 4);
        Assert.Equal(0f, rNode.WorldTransform.M24, 4);
        Assert.Equal(0f, rNode.WorldTransform.M34, 4);

        var transformed = Vector3.Transform(new Vector3(1, 0, 0), rNode.WorldTransform);
        Assert.Equal(10f, transformed.X, 4);
        Assert.Equal(21f, transformed.Y, 4);
        Assert.Equal(30f, transformed.Z, 4);

        Assert.Equal(9f, rNode.BoundsMin.X, 4);
        Assert.Equal(20f, rNode.BoundsMin.Y, 4);
        Assert.Equal(30f, rNode.BoundsMin.Z, 4);
        Assert.Equal(10f, rNode.BoundsMax.X, 4);
        Assert.Equal(21f, rNode.BoundsMax.Y, 4);
        Assert.Equal(30f, rNode.BoundsMax.Z, 4);
    }

    [Fact]
    public void Adapt_ParentChildHierarchyWithRotationAndTranslation_ComposesRowVectorCorrectly()
    {
        var scene = new Scene3D { Name = "Hierarchy" };
        var parent = new SceneNode("Parent")
        {
            LocalTransform = new Transform3D(
                new Vector3D(10, 0, 0),
                QuaternionD.FromAxisAngle(Vector3D.UnitZ, Math.PI / 2.0),
                Vector3D.One)
        };
        var child = new SceneNode("Child")
        {
            LocalTransform = new Transform3D(
                new Vector3D(0, 5, 0),
                QuaternionD.Identity,
                Vector3D.One)
        };
        parent.AddChild(child);
        scene.Graph.Root.AddChild(parent);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);
        var rChild = Assert.Single(Assert.Single(renderScene.RootNodes).Children);

        var expected = child.GetWorldMatrix().TransformPoint(Vector3D.Zero);
        Assert.Equal((float)expected.X, rChild.WorldTransform.Translation.X, 4);
        Assert.Equal((float)expected.Y, rChild.WorldTransform.Translation.Y, 4);
        Assert.Equal((float)expected.Z, rChild.WorldTransform.Translation.Z, 4);
        Assert.Equal(5f, rChild.WorldTransform.Translation.X, 4);
        Assert.Equal(0f, rChild.WorldTransform.Translation.Y, 4);
    }

    [Fact]
    public void Adapt_RootNodeWithNonIdentityLocalTransform_PropagatesToRootChildren()
    {
        var scene = new Scene3D { Name = "RootMoved" };
        scene.Graph.Root.LocalTransform.Position = new Vector3D(-3, 7, 11);

        var node = new SceneNode("Child");
        var mesh = new MeshData
        {
            Name = "Unit",
            Vertices = [new Vertex(new Vector3D(0, 0, 0)), new Vertex(new Vector3D(1, 0, 0)), new Vertex(new Vector3D(0, 1, 0))],
            Faces = [new Face([0, 1, 2])]
        };
        var obj = new SceneObject("Obj");
        obj.Meshes.Add(mesh);
        node.Object = obj;
        scene.Graph.Root.AddChild(node);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);
        var rNode = Assert.Single(renderScene.RootNodes);

        Assert.Equal(new Vector3(-3, 7, 11), rNode.WorldTransform.Translation);
        Assert.Equal(new Vector3(-3, 7, 11), renderScene.BoundsMin);
        Assert.Equal(new Vector3(-2, 8, 11), renderScene.BoundsMax);
    }

    [Fact]
    public void Adapt_VoxelGridWithNonZeroOrigin_SetsOffsetSceneBounds()
    {
        var scene = new Scene3D { Name = "OffsetVoxelScene" };
        var node = new SceneNode("VoxelNode");
        var grid = new VoxelGrid("OffsetGrid")
        {
            Origin = new VoxelPosition(-12, 70, 5)
        };
        grid.SetVoxel(new Voxel(new VoxelPosition(0, 0, 0), 1, new BlockState("minecraft", "stone")));
        var sceneObj = new SceneObject("VoxelObj");
        sceneObj.VoxelGrids.Add(grid);
        node.Object = sceneObj;
        scene.Graph.Root.AddChild(node);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        Assert.Equal(new Vector3(-12, 70, 5), renderScene.BoundsMin);
        Assert.Equal(new Vector3(-11, 71, 6), renderScene.BoundsMax);
    }


    [Fact]
    public void Adapt_HiddenParentNodeWithVisibleChild_ExcludesParentFromTotalsAndBounds_WhileKeepingChild()
    {
        var scene = new Scene3D { Name = "NeverRenderTest" };
        var hiddenParent = new SceneNode("HiddenParent") { IsVisible = false };
        var hiddenMesh = new MeshData
        {
            Name = "HiddenBox",
            Vertices =
            [
                new Vertex(new Vector3D(99, 99, 99)),
                new Vertex(new Vector3D(100, 99, 99)),
                new Vertex(new Vector3D(99, 100, 99))
            ],
            Faces = [new Face([0, 1, 2])]
        };
        hiddenParent.Object = new SceneObject("HiddenObj") { Meshes = { hiddenMesh } };

        var visibleChild = new SceneNode("VisibleChild") { IsVisible = true };
        var visibleMesh = new MeshData
        {
            Name = "VisibleTri",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces = [new Face([0, 1, 2])]
        };
        visibleChild.Object = new SceneObject("VisibleObj") { Meshes = { visibleMesh } };
        hiddenParent.AddChild(visibleChild);
        scene.Graph.Root.AddChild(hiddenParent);

        var renderScene = _adapter.Adapt(scene, RenderSettings.Default);

        var rParent = Assert.Single(renderScene.RootNodes);
        Assert.False(rParent.IsVisible);
        Assert.Empty(rParent.Meshes);

        var rChild = Assert.Single(rParent.Children);
        Assert.True(rChild.IsVisible);
        Assert.Single(rChild.Meshes);

        Assert.Equal(1, renderScene.TotalTriangles);
        Assert.Equal(3, renderScene.TotalVertices);
        Assert.Equal(new Vector3(0, 0, 0), renderScene.BoundsMin);
        Assert.Equal(new Vector3(1, 1, 0), renderScene.BoundsMax);
    }
}

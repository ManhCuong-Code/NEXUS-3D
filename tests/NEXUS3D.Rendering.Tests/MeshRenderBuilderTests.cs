using System.Numerics;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Rendering.Services;
using Xunit;

namespace NEXUS3D.Rendering.Tests;

public sealed class MeshRenderBuilderTests
{
    private readonly MeshRenderBuilder _builder = new();

    [Fact]
    public void BuildMesh_TriangulatesQuadFaceProperly()
    {
        var meshData = new MeshData
        {
            Name = "QuadMesh",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(1, 1, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces =
            [
                new Face([0, 1, 2, 3])
            ]
        };

        var renderMesh = _builder.Build(meshData);

        Assert.Equal("QuadMesh", renderMesh.Name);
        Assert.Equal(4, renderMesh.Positions.Length);
        // Quad becomes 2 triangles -> 6 indices
        Assert.Equal(6, renderMesh.Indices.Length);
        Assert.Equal(0, renderMesh.Indices[0]);
        Assert.Equal(1, renderMesh.Indices[1]);
        Assert.Equal(2, renderMesh.Indices[2]);
        Assert.Equal(0, renderMesh.Indices[3]);
        Assert.Equal(2, renderMesh.Indices[4]);
        Assert.Equal(3, renderMesh.Indices[5]);
    }

    [Fact]
    public void BuildMesh_GeneratesNormalsWhenMissing()
    {
        var meshData = new MeshData
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces =
            [
                new Face([0, 1, 2])
            ]
        };

        var renderMesh = _builder.Build(meshData);

        Assert.Equal(3, renderMesh.Normals.Length);
        // Face is on XY plane, normal should be along Z axis
        Assert.True(MathF.Abs(renderMesh.Normals[0].Z) > 0.9f);
    }

    [Fact]
    public void BuildMesh_GeneratesWireframeIndices()
    {
        var meshData = new MeshData
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 0, 0)),
                new Vertex(new Vector3D(0, 1, 0))
            ],
            Faces =
            [
                new Face([0, 1, 2])
            ]
        };

        var renderMesh = _builder.Build(meshData);

        // 1 triangle = 3 edges = 6 indices in line list
        Assert.Equal(6, renderMesh.WireframeIndices.Length);
    }

    [Fact]
    public void BuildMesh_EmptyMeshReturnsEmptyRenderMesh()
    {
        var meshData = new MeshData { Name = "Empty" };

        var renderMesh = _builder.Build(meshData);

        Assert.Equal("Empty", renderMesh.Name);
        Assert.Empty(renderMesh.Positions);
        Assert.Empty(renderMesh.Indices);
    }

    [Fact]
    public void BuildMesh_ConcaveQuad_UsesValidInternalDiagonal()
    {
        // Quad with reflex vertex at index 1: (2,0) -> (0.5,0.5) -> (0,2) -> (2,2)
        // Diagonal 0-2 lies outside the concave corner; valid triangulation must split along 1-3.
        var reflexAt1 = new MeshData
        {
            Name = "ConcaveQuad1",
            Vertices =
            [
                new Vertex(new Vector3D(2, 0, 0)),
                new Vertex(new Vector3D(0.5, 0.5, 0)),
                new Vertex(new Vector3D(0, 2, 0)),
                new Vertex(new Vector3D(2, 2, 0))
            ],
            Faces = [new Face([0, 1, 2, 3])]
        };

        var render1 = _builder.Build(reflexAt1);
        Assert.Equal(6, render1.Indices.Length);

        float area1 = 0f;
        for (int i = 0; i < render1.Indices.Length; i += 3)
        {
            Vector3 a = render1.Positions[render1.Indices[i]];
            Vector3 b = render1.Positions[render1.Indices[i + 1]];
            Vector3 c = render1.Positions[render1.Indices[i + 2]];
            Vector3 cross = Vector3.Cross(b - a, c - a);
            Assert.True(cross.Z < 0f || cross.Z > 0f);
            // Winding is CW in XY (signed area = -3.0, i.e. all triangles must have negative Z)
            Assert.True(cross.Z < 0f, $"Inverted triangle at {i / 3}: Z={cross.Z}");
            area1 += 0.5f * cross.Length();
        }
        Assert.Equal(3.0f, area1, precision: 4);

        // Quad with reflex vertex at index 2 (dart): (0,0) -> (2,0) -> (0.5,0.5) -> (0,2)
        var reflexAt2 = new MeshData
        {
            Name = "ConcaveQuad2",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(2, 0, 0)),
                new Vertex(new Vector3D(0.5, 0.5, 0)),
                new Vertex(new Vector3D(0, 2, 0))
            ],
            Faces = [new Face([0, 1, 2, 3])]
        };

        var render2 = _builder.Build(reflexAt2);
        Assert.Equal(6, render2.Indices.Length);

        float area2 = 0f;
        for (int i = 0; i < render2.Indices.Length; i += 3)
        {
            Vector3 a = render2.Positions[render2.Indices[i]];
            Vector3 b = render2.Positions[render2.Indices[i + 1]];
            Vector3 c = render2.Positions[render2.Indices[i + 2]];
            Vector3 cross = Vector3.Cross(b - a, c - a);
            Assert.True(cross.Z > 0f, $"Inverted triangle at {i / 3}: Z={cross.Z}");
            area2 += 0.5f * cross.Length();
        }
        Assert.Equal(1.0f, area2, precision: 4);
    }

    [Fact]
    public void BuildMesh_ConcaveNGonOnTilted3DPlane_EarClipsWithoutOverlapAndPreservesUVs()
    {
        // L-shaped 6-gon lying on plane z = x + y (normal = normalize(-1, -1, 1))
        var planeNormal = new Vector3D(-1, -1, 1).Normalize();
        var meshData = new MeshData
        {
            Name = "TiltedLShape",
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0), planeNormal, new Vector2D(0.0, 0.0)),
                new Vertex(new Vector3D(2, 0, 2), planeNormal, new Vector2D(1.0, 0.0)),
                new Vertex(new Vector3D(2, 1, 3), planeNormal, new Vector2D(1.0, 0.5)),
                new Vertex(new Vector3D(1, 1, 2), planeNormal, new Vector2D(0.5, 0.5)),
                new Vertex(new Vector3D(1, 2, 3), planeNormal, new Vector2D(0.5, 1.0)),
                new Vertex(new Vector3D(0, 2, 2), planeNormal, new Vector2D(0.0, 1.0))
            ],
            Faces = [new Face([0, 1, 2, 3, 4, 5])]
        };

        var renderMesh = _builder.Build(meshData);

        Assert.Equal(6, renderMesh.Positions.Length);
        Assert.Equal(12, renderMesh.Indices.Length); // 6-gon -> 4 triangles

        var expectedNormal = new Vector3((float)planeNormal.X, (float)planeNormal.Y, (float)planeNormal.Z);
        float totalArea = 0f;
        for (int i = 0; i < renderMesh.Indices.Length; i += 3)
        {
            Vector3 a = renderMesh.Positions[renderMesh.Indices[i]];
            Vector3 b = renderMesh.Positions[renderMesh.Indices[i + 1]];
            Vector3 c = renderMesh.Positions[renderMesh.Indices[i + 2]];
            Vector3 cross = Vector3.Cross(b - a, c - a);
            Assert.True(Vector3.Dot(cross, expectedNormal) > 0f);
            totalArea += 0.5f * cross.Length();
        }

        // XY projection area is 3.0; on plane z = x + y, area scale factor is sqrt(1 + 1 + 1) = sqrt(3)
        Assert.Equal(3.0f * MathF.Sqrt(3f), totalArea, precision: 3);
        Assert.Equal(new Vector2(0.5f, 0.5f), renderMesh.UVs[3]);
        Assert.Equal(expectedNormal, renderMesh.Normals[3]);
    }

    [Fact]
    public void BuildMesh_MixedExplicitAndMissingNormals_PreservesExplicitAndComputesMissing()
    {
        var meshData = new MeshData
        {
            Name = "MixedNormals",
            Vertices =
            [
                // Face 0: explicit +Z normals
                new Vertex(new Vector3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new Vertex(new Vector3D(1, 0, 0), new Vector3D(0, 0, 1)),
                new Vertex(new Vector3D(0, 1, 0), new Vector3D(0, 0, 1)),
                // Face 1: missing normals on tilted plane (0,0,0), (1,0,1), (0,1,0) -> normal = normalize(-1, 0, 1)
                new Vertex(new Vector3D(0, 0, 0), null),
                new Vertex(new Vector3D(1, 0, 1), null),
                new Vertex(new Vector3D(0, 1, 0), null)
            ],
            Faces =
            [
                new Face([0, 1, 2]),
                new Face([3, 4, 5])
            ]
        };

        var renderMesh = _builder.Build(meshData);

        Assert.Equal(6, renderMesh.Normals.Length);
        // Explicit normals preserved
        Assert.Equal(new Vector3(0, 0, 1), renderMesh.Normals[0]);
        Assert.Equal(new Vector3(0, 0, 1), renderMesh.Normals[1]);
        Assert.Equal(new Vector3(0, 0, 1), renderMesh.Normals[2]);

        // Missing normals computed from triangle geometry (not hardcoded Vector3.UnitY)
        var expectedComputed = Vector3.Normalize(new Vector3(-1f, 0f, 1f));
        for (int i = 3; i < 6; i++)
        {
            Assert.True(Vector3.Dot(renderMesh.Normals[i], expectedComputed) > 0.999f,
                $"Vertex {i} normal was {renderMesh.Normals[i]}, expected {expectedComputed}");
        }
    }

    [Fact]
    public void BuildMesh_LinesAndPointsTopology_PreservesPositionsBoundsAndWireframeIndices()
    {
        var linesMesh = new MeshData("Polyline", MeshTopology.Lines)
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(1, 2, 0)),
                new Vertex(new Vector3D(3, 2, 1))
            ],
            Faces =
            [
                new Face([0, 1, 2])
            ]
        };

        var renderLines = _builder.Build(linesMesh);
        Assert.Equal(3, renderLines.Positions.Length);
        Assert.Equal([0, 1, 1, 2], renderLines.WireframeIndices);
        Assert.Equal(new Vector3(0, 0, 0), renderLines.BoundsMin);
        Assert.Equal(new Vector3(3, 2, 1), renderLines.BoundsMax);

        var pointsMesh = new MeshData("PointCloud", MeshTopology.Points)
        {
            Vertices =
            [
                new Vertex(new Vector3D(-1, 0, 2), color: new Vector4D(1, 0, 0, 1)),
                new Vertex(new Vector3D(4, 5, -3), color: new Vector4D(0, 1, 0, 1))
            ]
        };

        var renderPoints = _builder.Build(pointsMesh);
        Assert.Equal(2, renderPoints.Positions.Length);
        Assert.Equal(new Vector4(1, 0, 0, 1), renderPoints.Colors[0]);
        Assert.Equal(new Vector3(-1, 0, -3), renderPoints.BoundsMin);
        Assert.Equal(new Vector3(4, 5, 2), renderPoints.BoundsMax);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildMesh_CollinearSubdivisionsOnTilted3DPlane_AvoidsSliversAndPreservesNormals(bool roundToF6)
    {
        // Construct an orthonormal tilted 3D plane: origin=(10,-5,3), U=norm(1,2,-1), N=norm(-1,2,3), V=N x U
        var origin = new Vector3D(10, -5, 3);
        var n = new Vector3D(-1, 2, 3).Normalize();
        var uRaw = new Vector3D(1, 2, -1);
        var u = (uRaw - n * Vector3D.Dot(uRaw, n)).Normalize();
        var v = Vector3D.Cross(n, u).Normalize();

        Vector3D ToTilted3D(double x, double y)
        {
            var p = origin + u * x + v * y;
            return roundToF6
                ? new Vector3D(Math.Round(p.X, 6), Math.Round(p.Y, 6), Math.Round(p.Z, 6))
                : p;
        }

        // CollinearL13: L-shape (area = 3.0) with collinear edge subdivisions
        (double X, double Y)[] l13Coords =
        [
            (0.0, 0.0), (1.0, 0.0), (2.0, 0.0),
            (2.0, 0.5), (2.0, 1.0),
            (1.5, 1.0), (1.0, 1.0),
            (1.0, 1.5), (1.0, 2.0),
            (0.5, 2.0), (0.0, 2.0),
            (0.0, 1.5), (0.0, 0.5)
        ];

        // CollinearU14: U-shape (area = 5.0) with collinear edge subdivisions
        (double X, double Y)[] u14Coords =
        [
            (0.0, 0.0), (1.5, 0.0), (3.0, 0.0),
            (3.0, 1.0), (3.0, 2.0),
            (2.5, 2.0), (2.0, 2.0),
            (2.0, 1.0), (1.0, 1.0),
            (1.0, 2.0), (0.5, 2.0), (0.0, 2.0),
            (0.0, 1.0), (0.0, 0.5)
        ];

        AssertTiltedPolygon(l13Coords, expectedArea: 3.0f, ToTilted3D, n, "CollinearL13");
        AssertTiltedPolygon(u14Coords, expectedArea: 5.0f, ToTilted3D, n, "CollinearU14");
    }

    private void AssertTiltedPolygon(
        (double X, double Y)[] coords2D,
        float expectedArea,
        Func<double, double, Vector3D> to3D,
        Vector3D planeNormal,
        string name)
    {
        var vertices = new List<Vertex>(coords2D.Length);
        var indices = new int[coords2D.Length];
        for (int i = 0; i < coords2D.Length; i++)
        {
            vertices.Add(new Vertex(to3D(coords2D[i].X, coords2D[i].Y)));
            indices[i] = i;
        }

        var mesh = new MeshData(name)
        {
            Vertices = vertices,
            Faces = [new Face(indices)]
        };

        var renderMesh = _builder.Build(mesh);
        int expectedTriCount = coords2D.Length - 2;
        Assert.Equal(expectedTriCount * 3, renderMesh.Indices.Length);

        var expectedN = new Vector3((float)planeNormal.X, (float)planeNormal.Y, (float)planeNormal.Z);
        float totalArea = 0f;
        for (int i = 0; i < renderMesh.Indices.Length; i += 3)
        {
            Vector3 a = renderMesh.Positions[renderMesh.Indices[i]];
            Vector3 b = renderMesh.Positions[renderMesh.Indices[i + 1]];
            Vector3 c = renderMesh.Positions[renderMesh.Indices[i + 2]];
            Vector3 cross = Vector3.Cross(b - a, c - a);
            float len = cross.Length();
            Assert.True(len > 1e-5f, $"{name} emitted degenerate sliver triangle {i / 3} with 2*area={len}");
            float dot = Vector3.Dot(cross / len, expectedN);
            Assert.True(dot > 0.99f, $"{name} triangle {i / 3} normal dot={dot} < 0.99");
            totalArea += 0.5f * len;
        }

        Assert.Equal(expectedArea, totalArea, precision: 3);
        for (int i = 0; i < renderMesh.Normals.Length; i++)
        {
            float dot = Vector3.Dot(renderMesh.Normals[i], expectedN);
            Assert.True(dot > 0.99f, $"{name} vertex {i} normal dot={dot} < 0.99");
        }
    }

    [Fact]
    public void BuildMesh_VeryThinValidWedgePolygon_StillTriangulatesCleanly()
    {
        // Sharp wedge with angle < 1e-3 rad so sliver-avoidance fallback (Pass 3) is exercised
        var mesh = new MeshData("ThinWedge")
        {
            Vertices =
            [
                new Vertex(new Vector3D(0, 0, 0)),
                new Vertex(new Vector3D(100, 0, 0)),
                new Vertex(new Vector3D(100, 0.001, 0)),
                new Vertex(new Vector3D(50, 0.0008, 0))
            ],
            Faces = [new Face([0, 1, 2, 3])]
        };

        var renderMesh = _builder.Build(mesh);
        Assert.Equal(6, renderMesh.Indices.Length);

        float area = 0f;
        for (int i = 0; i < renderMesh.Indices.Length; i += 3)
        {
            Vector3 a = renderMesh.Positions[renderMesh.Indices[i]];
            Vector3 b = renderMesh.Positions[renderMesh.Indices[i + 1]];
            Vector3 c = renderMesh.Positions[renderMesh.Indices[i + 2]];
            Vector3 cross = Vector3.Cross(b - a, c - a);
            Assert.True(cross.Z > 0f);
            area += 0.5f * cross.Length();
        }

        Assert.Equal(0.065f, area, precision: 4);
    }
}

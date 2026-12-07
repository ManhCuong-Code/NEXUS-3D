using System.Numerics;
using NEXUS3D.Domain.Mathematics;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Rendering.Domain;

namespace NEXUS3D.Rendering.Services;

/// <summary>
/// Prepares GPU-friendly RenderMesh from USM MeshData, supporting multi-material submesh partitioning,
/// vertex color preservation, triangulation, and wireframe generation.
/// </summary>
public sealed class MeshRenderBuilder
{
    public List<RenderMesh> BuildMulti(MeshData mesh, string? fallbackMaterialId = null)
    {
        if (mesh is null || mesh.Vertices.Count == 0)
        {
            return [new RenderMesh { Name = mesh?.Name ?? "EmptyMesh", MaterialId = fallbackMaterialId }];
        }

        if (mesh.Submeshes.Count <= 1)
        {
            return [Build(mesh, fallbackMaterialId)];
        }

        var results = new List<RenderMesh>(mesh.Submeshes.Count);
        for (int sIdx = 0; sIdx < mesh.Submeshes.Count; sIdx++)
        {
            var submesh = mesh.Submeshes[sIdx];
            int start = submesh.FaceStartIndex;
            int count = submesh.FaceCount;

            if (start < 0 || start >= mesh.Faces.Count || count <= 0)
            {
                continue;
            }

            int end = Math.Min(start + count, mesh.Faces.Count);
            var subFaces = new List<Face>(end - start);
            for (int f = start; f < end; f++)
            {
                subFaces.Add(mesh.Faces[f]);
            }

            string matId = submesh.MaterialId?.ToString() ?? fallbackMaterialId ?? "default";
            string name = $"{mesh.Name}_{submesh.Name}";

            var rMesh = BuildFromFaces(mesh, subFaces, name, matId);
            if (rMesh.TriangleCount > 0 ||
                (mesh.Topology is MeshTopology.Lines or MeshTopology.Points && rMesh.Positions.Length > 0))
            {
                results.Add(rMesh);
            }
        }

        return results.Count > 0 ? results : [Build(mesh, fallbackMaterialId)];
    }

    public RenderMesh Build(MeshData mesh, string? fallbackMaterialId = null)
    {
        if (mesh is null || mesh.Vertices.Count == 0)
        {
            return new RenderMesh
            {
                Name = mesh?.Name ?? "EmptyMesh",
                MaterialId = fallbackMaterialId
            };
        }

        string? matId = fallbackMaterialId;
        if (mesh.Submeshes.Count > 0 && mesh.Submeshes[0].MaterialId is { } subMatId)
        {
            matId = subMatId.ToString();
        }

        return BuildFromFaces(mesh, mesh.Faces, mesh.Name, matId);
    }

    private static RenderMesh BuildFromFaces(MeshData mesh, IReadOnlyList<Face> faces, string name, string? materialId)
    {
        var globalToLocal = new Dictionary<int, int>();
        var doublePositions = new List<Vector3D>();
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var colors = new List<Vector4>();

        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        var hasExplicitNormal = new List<bool>();
        bool hasMissingNormals = false;

        int GetOrAddVertex(int globalIdx)
        {
            if (globalToLocal.TryGetValue(globalIdx, out int localIdx))
            {
                return localIdx;
            }

            localIdx = positions.Count;
            globalToLocal[globalIdx] = localIdx;

            if (globalIdx >= 0 && globalIdx < mesh.Vertices.Count)
            {
                var v = mesh.Vertices[globalIdx];
                doublePositions.Add(v.Position);
                var p = new Vector3((float)v.Position.X, (float)v.Position.Y, (float)v.Position.Z);
                positions.Add(p);

                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);

                if (v.Normal.HasValue)
                {
                    var rawN = new Vector3((float)v.Normal.Value.X, (float)v.Normal.Value.Y, (float)v.Normal.Value.Z);
                    float lenSq = rawN.LengthSquared();
                    if (float.IsFinite(lenSq) && lenSq > 1e-12f)
                    {
                        normals.Add(MathF.Abs(lenSq - 1f) > 1e-5f ? rawN / MathF.Sqrt(lenSq) : rawN);
                        hasExplicitNormal.Add(true);
                    }
                    else
                    {
                        normals.Add(Vector3.Zero);
                        hasExplicitNormal.Add(false);
                        hasMissingNormals = true;
                    }
                }
                else
                {
                    normals.Add(Vector3.Zero);
                    hasExplicitNormal.Add(false);
                    hasMissingNormals = true;
                }

                if (v.TexCoord.HasValue)
                {
                    uvs.Add(new Vector2((float)v.TexCoord.Value.X, (float)v.TexCoord.Value.Y));
                }
                else
                {
                    uvs.Add(Vector2.Zero);
                }

                if (v.Color.HasValue)
                {
                    colors.Add(new Vector4((float)v.Color.Value.X, (float)v.Color.Value.Y, (float)v.Color.Value.Z, (float)v.Color.Value.W));
                }
                else
                {
                    colors.Add(Vector4.One);
                }
            }
            else
            {
                doublePositions.Add(Vector3D.Zero);
                positions.Add(Vector3.Zero);
                normals.Add(Vector3.Zero);
                hasExplicitNormal.Add(false);
                hasMissingNormals = true;
                uvs.Add(Vector2.Zero);
                colors.Add(Vector4.One);
            }

            return localIdx;
        }

        var triangleIndices = new List<int>(faces.Count * 3);
        var wireframeIndices = new List<int>(faces.Count * 6);

        foreach (var face in faces)
        {
            int count = face.VertexIndices.Count;
            if (mesh.Topology == MeshTopology.Lines && count >= 2)
            {
                var lineVerts = new int[count];
                for (int i = 0; i < count; i++)
                {
                    lineVerts[i] = GetOrAddVertex(face.VertexIndices[i]);
                }

                for (int i = 0; i < count - 1; i++)
                {
                    wireframeIndices.Add(lineVerts[i]);
                    wireframeIndices.Add(lineVerts[i + 1]);
                }

                continue;
            }

            if (mesh.Topology == MeshTopology.Points && count >= 1)
            {
                for (int i = 0; i < count; i++)
                {
                    GetOrAddVertex(face.VertexIndices[i]);
                }

                continue;
            }

            if (count < 3)
            {
                continue;
            }

            // Remap vertex indices to local submesh buffers
            var localVerts = new int[count];
            for (int i = 0; i < count; i++)
            {
                localVerts[i] = GetOrAddVertex(face.VertexIndices[i]);
            }

            // Wireframe edges
            for (int i = 0; i < count; i++)
            {
                wireframeIndices.Add(localVerts[i]);
                wireframeIndices.Add(localVerts[(i + 1) % count]);
            }

            // Triangulate
            if (count == 3)
            {
                triangleIndices.Add(localVerts[0]);
                triangleIndices.Add(localVerts[1]);
                triangleIndices.Add(localVerts[2]);
            }
            else
            {
                TriangulatePolygon(doublePositions, localVerts, triangleIndices);
            }
        }

        if (mesh.Topology == MeshTopology.Points && faces.Count == 0 && mesh.Vertices.Count > 0)
        {
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                GetOrAddVertex(i);
            }
        }

        var posArray = positions.ToArray();
        var normArray = normals.ToArray();

        // Auto-generate normals only for vertices missing explicit normals
        if (hasMissingNormals && triangleIndices.Count >= 3)
        {
            var computedNormals = GenerateFlatNormals(posArray, triangleIndices);
            for (int i = 0; i < normArray.Length; i++)
            {
                if (!hasExplicitNormal[i])
                {
                    normArray[i] = computedNormals[i];
                }
            }
        }
        else if (hasMissingNormals)
        {
            for (int i = 0; i < normArray.Length; i++)
            {
                if (!hasExplicitNormal[i])
                {
                    normArray[i] = Vector3.UnitY;
                }
            }
        }

        return new RenderMesh
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Topology = mesh.Topology is MeshTopology.Lines or MeshTopology.Points ? mesh.Topology : MeshTopology.Triangles,
            Positions = posArray,
            Normals = normArray,
            UVs = uvs.ToArray(),
            Colors = colors.ToArray(),
            Indices = triangleIndices.ToArray(),
            WireframeIndices = wireframeIndices.ToArray(),
            MaterialId = materialId,
            BoundsMin = min == new Vector3(float.MaxValue) ? Vector3.Zero : min,
            BoundsMax = max == new Vector3(float.MinValue) ? Vector3.Zero : max
        };
    }

    private static void TriangulatePolygon(
        IReadOnlyList<Vector3D> positions,
        int[] localVerts,
        List<int> triangleIndices)
    {
        int count = localVerts.Length;
        Vector3D p0 = positions[localVerts[0]];

        // Compute Newell's polygon normal in double precision shifted by p0 for stability
        double nx = 0.0, ny = 0.0, nz = 0.0;
        for (int i = 0; i < count; i++)
        {
            Vector3D a = positions[localVerts[i]] - p0;
            Vector3D b = positions[localVerts[(i + 1) % count]] - p0;

            nx += (a.Y - b.Y) * (a.Z + b.Z);
            ny += (a.Z - b.Z) * (a.X + b.X);
            nz += (a.X - b.X) * (a.Y + b.Y);
        }

        double normalLenSq = nx * nx + ny * ny + nz * nz;
        if (!double.IsFinite(normalLenSq) || normalLenSq <= 1e-24)
        {
            // Degenerate / zero-area polygon fallback to fan (produces [0,1,2,0,2,3] for quads)
            for (int i = 1; i < count - 1; i++)
            {
                triangleIndices.Add(localVerts[0]);
                triangleIndices.Add(localVerts[i]);
                triangleIndices.Add(localVerts[i + 1]);
            }
            return;
        }

        double invLen = 1.0 / Math.Sqrt(normalLenSq);
        double normX = nx * invLen;
        double normY = ny * invLen;
        double normZ = nz * invLen;

        // Construct orthonormal 2D basis (U, V) on the polygon plane
        double upX = Math.Abs(normX) < 0.9 ? 1.0 : 0.0;
        double upY = Math.Abs(normX) < 0.9 ? 0.0 : 1.0;
        double upZ = 0.0;

        // U = Normalize(Cross(N, up))
        double ux = normY * upZ - normZ * upY;
        double uy = normZ * upX - normX * upZ;
        double uz = normX * upY - normY * upX;
        double uLen = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        if (uLen <= 1e-12)
        {
            for (int i = 1; i < count - 1; i++)
            {
                triangleIndices.Add(localVerts[0]);
                triangleIndices.Add(localVerts[i]);
                triangleIndices.Add(localVerts[i + 1]);
            }
            return;
        }

        ux /= uLen;
        uy /= uLen;
        uz /= uLen;

        // V = Normalize(Cross(N, U))
        double vx = normY * uz - normZ * uy;
        double vy = normZ * ux - normX * uz;
        double vz = normX * uy - normY * ux;
        double vLen = Math.Sqrt(vx * vx + vy * vy + vz * vz);
        vx /= vLen;
        vy /= vLen;
        vz /= vLen;

        var proj = new (double X, double Y)[count];
        for (int i = 0; i < count; i++)
        {
            Vector3D d = positions[localVerts[i]] - p0;
            proj[i] = (
                d.X * ux + d.Y * uy + d.Z * uz,
                d.X * vx + d.Y * vy + d.Z * vz);
        }

        double signedArea2 = 0.0;
        for (int i = 0; i < count; i++)
        {
            var a = proj[i];
            var b = proj[(i + 1) % count];
            signedArea2 += a.X * b.Y - b.X * a.Y;
        }

        double windingSign = signedArea2 >= 0.0 ? 1.0 : -1.0;
        double areaEps = Math.Max(1e-18, Math.Abs(signedArea2) * 1e-10);

        var remaining = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            remaining.Add(i);
        }

        while (remaining.Count > 3)
        {
            int remCount = remaining.Count;
            bool earFound = false;

            // Pass 1: healthy non-sliver convex ear without any other vertex inside or on boundary
            // Start search at vertex offset i = 1 so convex quads emit [0, 1, 2, 0, 2, 3].
            earFound = TryClipEarPass(
                proj, localVerts, remaining, triangleIndices, remCount, areaEps, windingSign,
                avoidSlivers: true, strictInteriorOnly: false);

            // Pass 2: healthy non-sliver ear allowing collinear boundary points (strict interior empty)
            if (!earFound)
            {
                earFound = TryClipEarPass(
                    proj, localVerts, remaining, triangleIndices, remCount, areaEps, windingSign,
                    avoidSlivers: true, strictInteriorOnly: true);
            }

            // Pass 3: any convex ear (handles genuinely thin valid polygons) without boundary vertices
            if (!earFound)
            {
                earFound = TryClipEarPass(
                    proj, localVerts, remaining, triangleIndices, remCount, areaEps, windingSign,
                    avoidSlivers: false, strictInteriorOnly: false);
            }

            // Pass 4: any convex ear allowing collinear boundary points (strict interior empty)
            if (!earFound)
            {
                earFound = TryClipEarPass(
                    proj, localVerts, remaining, triangleIndices, remCount, areaEps, windingSign,
                    avoidSlivers: false, strictInteriorOnly: true);
            }

            // Pass 5: pick the remaining ear with the largest positive cross product (or i = 1 fallback)
            if (!earFound)
            {
                int bestI = 1 % remCount;
                double bestCross = double.NegativeInfinity;
                for (int step = 0; step < remCount; step++)
                {
                    int i = (1 + step) % remCount;
                    int prevIdx = remaining[(i - 1 + remCount) % remCount];
                    int currIdx = remaining[i];
                    int nextIdx = remaining[(i + 1) % remCount];

                    double cross = Cross2D(proj[prevIdx], proj[currIdx], proj[nextIdx]) * windingSign;
                    if (cross > bestCross)
                    {
                        bestCross = cross;
                        bestI = i;
                    }
                }

                int chosenPrev = remaining[(bestI - 1 + remCount) % remCount];
                int chosenCurr = remaining[bestI];
                int chosenNext = remaining[(bestI + 1) % remCount];
                triangleIndices.Add(localVerts[chosenPrev]);
                triangleIndices.Add(localVerts[chosenCurr]);
                triangleIndices.Add(localVerts[chosenNext]);
                remaining.RemoveAt(bestI);
            }
        }

        if (remaining.Count == 3)
        {
            triangleIndices.Add(localVerts[remaining[0]]);
            triangleIndices.Add(localVerts[remaining[1]]);
            triangleIndices.Add(localVerts[remaining[2]]);
        }
    }

    private static bool TryClipEarPass(
        (double X, double Y)[] proj,
        int[] localVerts,
        List<int> remaining,
        List<int> triangleIndices,
        int remCount,
        double areaEps,
        double windingSign,
        bool avoidSlivers,
        bool strictInteriorOnly)
    {
        for (int step = 0; step < remCount; step++)
        {
            int i = (1 + step) % remCount;
            int prevIdx = remaining[(i - 1 + remCount) % remCount];
            int currIdx = remaining[i];
            int nextIdx = remaining[(i + 1) % remCount];

            var a = proj[prevIdx];
            var b = proj[currIdx];
            var c = proj[nextIdx];

            double cross = Cross2D(a, b, c) * windingSign;
            if (cross <= areaEps)
            {
                continue;
            }

            if (avoidSlivers && IsSliverEar(a, b, c, cross))
            {
                continue;
            }

            if (avoidSlivers && remCount == 4)
            {
                int oppositeIdx = remaining[(i + 2) % remCount];
                var opp = proj[oppositeIdx];
                double remCross = Cross2D(a, c, opp) * windingSign;
                if (remCross <= areaEps || IsSliverEar(a, c, opp, remCross))
                {
                    continue;
                }
            }

            bool containsOther = false;
            for (int j = 0; j < remCount; j++)
            {
                int testIdx = remaining[j];
                if (testIdx == prevIdx || testIdx == currIdx || testIdx == nextIdx)
                {
                    continue;
                }

                var p = proj[testIdx];
                if (PointInTriangle2D(p, a, b, c, areaEps, strictInteriorOnly, windingSign) ||
                    (avoidSlivers && IsNearSegment2D(p, a, c)))
                {
                    containsOther = true;
                    break;
                }
            }

            if (!containsOther)
            {
                triangleIndices.Add(localVerts[prevIdx]);
                triangleIndices.Add(localVerts[currIdx]);
                triangleIndices.Add(localVerts[nextIdx]);
                remaining.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    private static bool IsSliverEar((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, double cross)
    {
        double abx = b.X - a.X, aby = b.Y - a.Y;
        double bcx = c.X - b.X, bcy = c.Y - b.Y;
        double lenSq1 = abx * abx + aby * aby;
        double lenSq2 = bcx * bcx + bcy * bcy;
        double lenProdSq = lenSq1 * lenSq2;
        if (!double.IsFinite(lenProdSq) || lenProdSq <= 1e-24)
        {
            return true;
        }

        double sinAngle = cross / Math.Sqrt(lenProdSq);
        return sinAngle < 1e-3;
    }

    private static bool IsNearSegment2D((double X, double Y) p, (double X, double Y) a, (double X, double Y) c)
    {
        double acx = c.X - a.X, acy = c.Y - a.Y;
        double acLenSq = acx * acx + acy * acy;
        if (!double.IsFinite(acLenSq) || acLenSq <= 1e-24)
        {
            return false;
        }

        double apx = p.X - a.X, apy = p.Y - a.Y;
        double cpx = p.X - c.X, cpy = p.Y - c.Y;
        double dotA = apx * acx + apy * acy;
        double dotC = -(cpx * acx + cpy * acy);
        if (dotA <= 0.0 || dotC <= 0.0)
        {
            return false;
        }

        double minEdgeSq = Math.Min(apx * apx + apy * apy, cpx * cpx + cpy * cpy);
        double prodSq = acLenSq * minEdgeSq;
        if (!double.IsFinite(prodSq) || prodSq <= 1e-24)
        {
            return true;
        }

        double crossAbs = Math.Abs(Cross2D(a, c, p));
        return crossAbs < 1e-3 * Math.Sqrt(prodSq);
    }

    private static double Cross2D((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool PointInTriangle2D(
        (double X, double Y) p,
        (double X, double Y) a,
        (double X, double Y) b,
        (double X, double Y) c,
        double eps,
        bool strictInteriorOnly,
        double windingSign)
    {
        double d1 = Cross2D(a, b, p) * windingSign;
        double d2 = Cross2D(b, c, p) * windingSign;
        double d3 = Cross2D(c, a, p) * windingSign;

        if (strictInteriorOnly)
        {
            return d1 > eps && d2 > eps && d3 > eps;
        }

        bool hasNeg = (d1 < -eps) || (d2 < -eps) || (d3 < -eps);
        bool hasPos = (d1 > eps) || (d2 > eps) || (d3 > eps);
        return !(hasNeg && hasPos);
    }

    private static Vector3[] GenerateFlatNormals(Vector3[] positions, List<int> indices)
    {
        var normals = new Vector3[positions.Length];

        for (int i = 0; i < indices.Count; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];

            if (i0 >= 0 && i1 >= 0 && i2 >= 0 &&
                i0 < positions.Length && i1 < positions.Length && i2 < positions.Length)
            {
                var v0 = positions[i0];
                var v1 = positions[i1];
                var v2 = positions[i2];

                var cross = Vector3.Cross(v1 - v0, v2 - v0);
                float crossLen = cross.Length();
                if (float.IsFinite(crossLen) && crossLen > 0f)
                {
                    var n = cross / crossLen;
                    if (float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z))
                    {
                        normals[i0] += n;
                        normals[i1] += n;
                        normals[i2] += n;
                    }
                }
            }
        }

        for (int i = 0; i < normals.Length; i++)
        {
            var len = normals[i].Length();
            normals[i] = len > 0.0001f ? normals[i] / len : Vector3.UnitY;
        }

        return normals;
    }
}

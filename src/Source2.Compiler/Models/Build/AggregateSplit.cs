namespace Source2.Compiler.Maps;

/// <summary>
/// The cut WRB_BuildAggregate's fragments go through: Step_SplittingMeshWith (rc 0923 180260710, the only call
/// from WRB_BuildAggregate at 180268ef5; rc 1124 the test at 180261d10) keeps a fragment whose welded CMesh has
/// fewer than <see cref="Limit"/> vertices (<c>*(uint *)(mesh + 0x18) &lt; 0xffe0</c>, after the weld at 0 and the
/// tangent check), else logs "Splitting mesh with %i verts %i tris" and cuts it with 18025fdd0
/// (<see cref="Pieces"/>), each piece through CMesh_SubsetByIndices (1812de310, <see cref="Subset"/>). Every
/// entry of the fragment's group is copied once per piece, pieces outer, entries inner, the entry's fields kept
/// and only its mesh replaced (WRBMeshEntry_Copy 180230200). Ledger 404.
/// </summary>
public static class AggregateSplit
{
    /// <summary>A welded vertex count at or past this is cut (cmp [rdi+0x18], 0xffdf; ja).</summary>
    public const int Limit = 0xffe0;

    /// <summary>A piece takes triangles while its vertex count stays at or under this (18025fdd0: cmp ecx, 0xffdf; ja breaks).</summary>
    public const int PieceMax = 0xffdf;

    /// <summary>Whether Step_SplittingMeshWith cuts a welded fragment of <paramref name="vertexCount"/> vertices.</summary>
    public static bool Cuts(int vertexCount) => (uint)vertexCount >= Limit;

    private struct Centre
    {
        public float X, Y, Z;
        public int Triangle;
    }

    /// <summary>
    /// 18025fdd0: the pieces of a triangle list, each the triangle numbers it takes in order. The position is a
    /// vertex's first three floats (the routine reads *(float *)(vertices + stride * 4 * index) and +4, +8).
    /// <list type="number">
    /// <item>Each triangle's centre, ((v1 + v0) + v2) * 0.33333334f per axis (18025feaa..18025ff03: v1 loaded
    /// first, v0 added, then v2; 0x3eaaaaab at 182a9e85c), with its number.</item>
    /// <item>While triangles remain from <c>start</c>: the bounds of the remaining centres (minss / maxss from
    /// FLT_MAX / -FLT_MAX, 182a9ef80), extents |max - min|; the axis is x when dx &gt; dy and dx &gt; dz, z when
    /// dx &gt; dy otherwise, y when dy &gt; dz, else z (1802600af..1802600d1).</item>
    /// <item>std::sort of the remaining centres on that axis (18028dcc0 with its piece 180294e00, MSVC _Sort_unchecked, ideal = count,
    /// less = a[axis] &lt; b[axis]).</item>
    /// <item>A fresh used-vertex bitmap the vertex count long (18013f0c0, zeroed by 18208a930); triangles are
    /// taken in sorted order until (corners not yet used, each counted) + used vertices passes
    /// <see cref="PieceMax"/> (1802601c2), each taken corner marked and counted once.</item>
    /// </list>
    /// </summary>
    public static List<int[]> Pieces(float[] vertices, int stride, int[] indices)
    {
        var vertexCount = vertices.Length / stride;
        var count = indices.Length / 3;
        var centres = new Centre[count];
        for (var t = 0; t < count; t++)
        {
            int a = indices[3 * t] * stride, b = indices[3 * t + 1] * stride, c = indices[3 * t + 2] * stride;
            centres[t] = new Centre
            {
                X = (vertices[b] + vertices[a] + vertices[c]) * 0.33333334f,
                Y = (vertices[b + 1] + vertices[a + 1] + vertices[c + 1]) * 0.33333334f,
                Z = (vertices[b + 2] + vertices[a + 2] + vertices[c + 2]) * 0.33333334f,
                Triangle = t,
            };
        }
        var pieces = new List<int[]>();
        var start = 0;
        while (start < count)
        {
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = -float.MaxValue, maxY = -float.MaxValue, maxZ = -float.MaxValue;
            for (var i = start; i < count; i++)
            {
                var p = centres[i];
                // minss dst, src: dst < src ? dst : src; maxss: dst > src ? dst : src.
                minX = minX < p.X ? minX : p.X;
                minY = minY < p.Y ? minY : p.Y;
                minZ = minZ < p.Z ? minZ : p.Z;
                maxX = maxX > p.X ? maxX : p.X;
                maxY = maxY > p.Y ? maxY : p.Y;
                maxZ = maxZ > p.Z ? maxZ : p.Z;
            }
            float dx = MathF.Abs(maxX - minX), dy = MathF.Abs(maxY - minY), dz = MathF.Abs(maxZ - minZ);
            var axis = dx > dy ? (dx > dz ? 0 : 2) : (dy > dz ? 1 : 2);
            MsvcSort.Sort(centres.AsSpan(start), axis switch
            {
                0 => (Func<Centre, Centre, bool>)((l, r) => l.X < r.X),
                1 => (l, r) => l.Y < r.Y,
                _ => (l, r) => l.Z < r.Z,
            });
            var used = new bool[vertexCount];
            var taken = 0;
            var piece = new List<int>();
            while (start < count)
            {
                var t = centres[start].Triangle;
                int i0 = indices[3 * t], i1 = indices[3 * t + 1], i2 = indices[3 * t + 2];
                var fresh = (used[i0] ? 0u : 1u) + (used[i1] ? 0u : 1u) + (used[i2] ? 0u : 1u);
                if (PieceMax < fresh + (uint)taken)
                    break;
                start++;
                foreach (var i in (ReadOnlySpan<int>)[i0, i1, i2])
                    if (!used[i])
                    {
                        used[i] = true;
                        taken++;
                    }
                piece.Add(t);
            }
            pieces.Add([.. piece]);
        }
        return pieces;
    }

    /// <summary>The index list of <paramref name="triangles"/> (each triangle's three corners, in order).</summary>
    public static int[] Corners(int[] indices, int[] triangles)
    {
        var corners = new int[triangles.Length * 3];
        for (var k = 0; k < triangles.Length; k++)
            for (var c = 0; c < 3; c++)
                corners[3 * k + c] = indices[3 * triangles[k] + c];
        return corners;
    }

    /// <summary>
    /// CMesh_SubsetByIndices (1812de310): the vertices <paramref name="corners"/> uses, in first-use order (its
    /// hash map from source to new index appends a source vertex the first time it is met), and the corners
    /// renumbered; each vertex copied whole (181371310, the source's floats per vertex).
    /// </summary>
    public static (float[] Vertices, int[] Indices) Subset(float[] vertices, int stride, int[] corners)
    {
        var map = new Dictionary<int, int>();
        var order = new List<int>();
        var renumbered = new int[corners.Length];
        for (var k = 0; k < corners.Length; k++)
        {
            if (!map.TryGetValue(corners[k], out var n))
            {
                n = order.Count;
                map[corners[k]] = n;
                order.Add(corners[k]);
            }
            renumbered[k] = n;
        }
        var subset = new float[order.Count * stride];
        for (var n = 0; n < order.Count; n++)
            Array.Copy(vertices, order[n] * stride, subset, n * stride, stride);
        return (subset, renumbered);
    }
}

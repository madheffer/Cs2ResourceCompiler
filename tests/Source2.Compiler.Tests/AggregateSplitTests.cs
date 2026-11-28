using Source2.Compiler.Maps;
using Xunit;

namespace Source2.Compiler.Tests;

/// <summary>
/// AggregateSplit (Step_SplittingMeshWith's cut, 18025fdd0, and CMesh_SubsetByIndices, 1812de310; ledger 404).
/// Byte parity is checked end to end on the map side (cs2-map-compiler tools/realmaps/aggsplit.sh: the
/// s2c_aggsplit probes' agg_prop swat_van models against Valve's compile); these pin the routine's own rules.
/// </summary>
public class AggregateSplitTests
{
    // A grid of quads, n x n cells, (n + 1)^2 vertices, positions only, row by row.
    private static (float[] Vertices, int[] Indices) Grid(int n, float stepX = 1f, float stepY = 1f)
    {
        var v = new float[(n + 1) * (n + 1) * 3];
        for (var y = 0; y <= n; y++)
            for (var x = 0; x <= n; x++)
            {
                var at = ((y * (n + 1)) + x) * 3;
                (v[at], v[at + 1], v[at + 2]) = (x * stepX, y * stepY, 0f);
            }
        var idx = new List<int>();
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                int a = (y * (n + 1)) + x, b = a + 1, c = a + n + 1, d = c + 1;
                idx.AddRange([a, b, c, b, d, c]);
            }
        return (v, [.. idx]);
    }

    [Fact]
    public void Limit_is_0xffe0_welded_vertices()
    {
        Assert.False(AggregateSplit.Cuts(0xffdf));
        Assert.True(AggregateSplit.Cuts(0xffe0));
        Assert.True(AggregateSplit.Cuts(65697)); // swat_van_generic_1's LOD0 draw
    }

    [Fact]
    public void Pieces_cover_every_triangle_once_and_stay_under_the_piece_limit()
    {
        var (v, idx) = Grid(300); // 90,601 vertices, 180,000 triangles
        var pieces = AggregateSplit.Pieces(v, 3, idx);
        Assert.True(pieces.Count >= 2);
        var seen = new bool[idx.Length / 3];
        foreach (var piece in pieces)
        {
            Assert.NotEmpty(piece);
            var corners = AggregateSplit.Corners(idx, piece);
            Assert.True(corners.Distinct().Count() <= AggregateSplit.PieceMax);
            foreach (var t in piece)
            {
                Assert.False(seen[t]);
                seen[t] = true;
            }
        }
        Assert.All(seen, Assert.True);
    }

    [Fact]
    public void A_piece_is_full_before_the_next_starts()
    {
        // Every piece but the last stops only because its next triangle would pass 0xffdf vertices.
        var (v, idx) = Grid(300);
        var pieces = AggregateSplit.Pieces(v, 3, idx);
        for (var p = 0; p < pieces.Count - 1; p++)
        {
            var used = AggregateSplit.Corners(idx, pieces[p]).ToHashSet();
            var next = pieces[p + 1][0];
            var fresh = Enumerable.Range(0, 3).Count(c => !used.Contains(idx[(3 * next) + c]));
            Assert.True(used.Count + fresh > AggregateSplit.PieceMax);
        }
    }

    [Fact]
    public void First_cut_runs_along_the_longest_axis()
    {
        // A grid ten times longer in y than in x: the first piece is the low-y end (centres sorted on y).
        var (v, idx) = Grid(300, stepX: 0.1f, stepY: 1f);
        var first = AggregateSplit.Pieces(v, 3, idx)[0];
        var maxY = first.Max(t => Enumerable.Range(0, 3).Max(c => v[(idx[(3 * t) + c] * 3) + 1]));
        Assert.True(maxY < 300f * 0.8f);
        Assert.Equal(0f, first.Min(t => Enumerable.Range(0, 3).Min(c => v[(idx[(3 * t) + c] * 3) + 1])));
    }

    [Fact]
    public void Subset_keeps_first_use_order()
    {
        float[] v = [0, 0, 0, 1, 0, 0, 2, 0, 0, 3, 0, 0];
        var (sv, si) = AggregateSplit.Subset(v, 3, [2, 0, 3, 3, 0, 2]);
        Assert.Equal([2f, 0, 0, 0, 0, 0, 3, 0, 0], sv);
        Assert.Equal([0, 1, 2, 2, 1, 0], si);
    }
}

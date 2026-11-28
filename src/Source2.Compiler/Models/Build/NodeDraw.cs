using Source2.Compiler.Meshopt;

namespace Source2.Compiler.Maps;

/// <summary>
/// One world node draw from its source entry (GROUND_TRUTH 34): what the
/// model compiler does to the in-memory ModelDoc mesh the node builds.
/// <list type="number">
/// <item>CMesh_Weld at 1e-7 over every stream, vertices renumbered by first
/// use (<see cref="Physics.MeshWeld"/>).</item>
/// <item>meshopt optimizeVertexCacheTable, then optimizeOverdraw at 1.03 on
/// the positions (<see cref="MeshoptOptimizers"/>).</item>
/// <item>An aggregate: meshopt 1.0 buildMeshletsFlex (255 vertices, 48
/// triangles, the cone weight given), each meshlet through
/// optimizeMeshletLevel 4, a meshlet with an odd triangle count padded with
/// its last index three times (<see cref="MeshoptMeshlets"/>).</item>
/// <item>The vertices reordered by first use in the final index list
/// (optimizeVertexFetch): every draw of atixref's 1,270 is in that order
/// (VertexOrderProbe).</item>
/// </list>
/// In AddDrawDescriptors (1802ed7f0): meshopt_optimizeVertexCache 1812b9370 (the table version) and
/// optimizeOverdraw run unless the draw's CMesh +0x150 is set, which only a groom compile does (CompileMesh
/// 1802f9cc0, compile info +0xa8); a meshlet draw goes through CMeshletBuilder_BuildDraw 180306280 (BuildRange over
/// the whole draw, its +0x30 sub-ranges being the rigid-bone split's, then optimizeVertexFetchRemap and the buffer
/// remaps), any other through 180311980 (the same remaps).
/// </summary>
public static class NodeDraw
{
    /// <summary>Meshlet sizes of an aggregate draw (AddDrawDescriptors' meshopt call).</summary>
    public const int MeshletVertices = 255, MeshletTriangles = 48;

    /// <summary>
    /// The cone weight an aggregate's meshlets are built with: gameinfo ResourceCompiler/MeshCompiler/MeshletConeWeight
    /// (180301650, GetGameInfoFloat default 0.05; CS2 sets .15) when the material culls back faces (AllowBackfaceCulling
    /// and not DoubleSided), else 0. The same constructor reads SceneSystem/RenderMeshlets (default false, absent in CS2):
    /// on is not ported.
    /// </summary>
    public static float ConeWeight(bool backfaceCulled)
    {
        if (Compiling.GameInfo.Bool("SceneSystem/RenderMeshlets", false))
            throw new NotSupportedException("gameinfo SceneSystem/RenderMeshlets (180301650 +0xda) is not ported");
        return backfaceCulled ? Compiling.GameInfo.Float("ResourceCompiler/MeshCompiler/MeshletConeWeight", 0.05f) : 0f;
    }

    /// <summary>
    /// A texcoord stream's vertex format (GROUND_TRUTH 44): R32G32_FLOAT when
    /// the stream is high precision (+0x1d, or its aggregate run promoted by
    /// <see cref="RunPrecise"/>), else R16G16_SNORM when every unflagged draw
    /// of its draw set (the draws sharing its vertex buffer) lies in [-1, 1]
    /// (1802f6840, 1802fc990), else R16G16_FLOAT. atixref: all 824 world
    /// draws and 472 agg_prop streams.
    /// </summary>
    public static string TexcoordFormat(bool precise, IEnumerable<float> drawSetMaxima)
        => precise ? "R32G32_FLOAT" : drawSetMaxima.All(m => m <= 1f) ? "R16G16_SNORM" : "R16G16_FLOAT";

    /// <summary>
    /// An aggregate run's promotion (180258310, inlined in
    /// WRBNode_BuildPropAggregates): one high precision stream or one value
    /// past 16 (180d4a120) makes every texcoord stream of the run high
    /// precision. A run spans all of its render cluster models.
    /// </summary>
    public static bool RunPrecise(IEnumerable<(bool Precise, float Max)> run) => run.Any(r => r.Precise || r.Max > 16f);

    /// <summary>
    /// A built draw: <see cref="Vertices"/> in fetch order (the source stride),
    /// <see cref="Indices"/> into them, padding triangles included, and for
    /// an aggregate its meshlets (vertex and triangle ranges, triangles
    /// counted with their padding).
    /// </summary>
    /// <param name="DensityIndices">The triangles as AddDrawDescriptors' UV density sees them
    /// (1812d9920): welded, before the meshlet build turns some triangles' corners
    /// (capture_uvdensity.py on ze_hold_em_p), in the final vertex numbering.</param>
    public sealed record Result(float[] Vertices, int VertexCount, int[] Indices, IReadOnlyList<MeshoptMeshlets.Meshlet> Meshlets, int[]? DensityIndices = null);

    /// <summary>
    /// Builds one draw. <paramref name="vertices"/> holds <paramref name="stride"/>
    /// floats a vertex, the position at <paramref name="positionOffset"/>;
    /// <paramref name="streams"/> describe them for the weld.
    /// </summary>
    public static Result Build(float[] vertices, int stride, int positionOffset, int[] indices, IReadOnlyList<Physics.MeshWeld.Stream> streams,
                               bool aggregate, float coneWeight)
        => Build(vertices, stride, positionOffset, indices, streams, aggregate, coneWeight, false);

    /// <summary>As above; <paramref name="corners"/> welds the mesh unrolled to its corners.</summary>
    /// <param name="corners">The mesh went through WRB_MeshesToModelDoc's round trip, which hands CMesh_Weld one
    /// vertex per corner in index order, indices 0..n-1 (capture_weldinput.py on Mako's pipec_2, ledger 320): the
    /// weld then visits corners in index order, so of two vertices within tolerance the one used first leads.</param>
    public static Result Build(float[] vertices, int stride, int positionOffset, int[] indices, IReadOnlyList<Physics.MeshWeld.Stream> streams,
                               bool aggregate, float coneWeight, bool corners)
    {
        var weldInput = vertices;
        var weldIndices = indices;
        if (corners)
        {
            weldInput = new float[indices.Length * stride];
            for (var i = 0; i < indices.Length; i++)
                Array.Copy(vertices, indices[i] * stride, weldInput, i * stride, stride);
            weldIndices = [.. Enumerable.Range(0, indices.Length)];
        }
        var (welded, weldedIndices) = Physics.MeshWeld.Weld(weldInput, stride, weldIndices, streams, 1e-7f, true);
        var count = welded.Length / stride;
        var positions = new float[count * 3];
        for (var v = 0; v < count; v++)
            for (var k = 0; k < 3; k++)
                positions[(v * 3) + k] = welded[(v * stride) + positionOffset + k];
        var ordered = MeshoptOptimizers.OptimizeOverdraw(MeshoptOptimizers.OptimizeVertexCache(weldedIndices, count), positions, count, 3, 1.03f);
        var meshlets = new List<MeshoptMeshlets.Meshlet>();
        if (aggregate)
        {
            // buildMeshlets sees the vertices renumbered by first use in the overdraw output
            // (capture_meshletbuild.py on Mako, ledger 320); its meshlet vertices are mapped back.
            var (firstUse, firstUseRemap) = MeshoptOptimizers.RenumberByFirstUse(ordered);
            var firstUsePositions = new float[firstUseRemap.Length * 3];
            for (var v = 0; v < firstUseRemap.Length; v++)
                Array.Copy(positions, firstUseRemap[v] * 3, firstUsePositions, v * 3, 3);
            var built = MeshoptMeshlets.Build(firstUse, firstUsePositions, firstUseRemap.Length, 3, MeshletVertices, MeshletTriangles, MeshletTriangles, coneWeight);
            for (var v = 0; v < built.Vertices.Count; v++)
                built.Vertices[v] = firstUseRemap[built.Vertices[v]];
            var final = new List<int>(ordered.Length + 3);
            foreach (var m in built.Meshlets)
            {
                MeshoptMeshlets.OptimizeLevel(built.Vertices, m.VertexOffset, m.VertexCount, built.Triangles, m.TriangleOffset, m.TriangleCount, 4);
                var first = final.Count / 3;
                for (var k = 0; k < m.TriangleCount * 3; k++)
                    final.Add(built.Vertices[m.VertexOffset + built.Triangles[m.TriangleOffset + k]]);
                var triangles = m.TriangleCount;
                if ((triangles & 1) != 0)
                {
                    final.AddRange([final[^1], final[^1], final[^1]]);
                    triangles++;
                }
                meshlets.Add(new MeshoptMeshlets.Meshlet(m.VertexOffset, first, m.VertexCount, triangles));
            }
            ordered = [.. final];
        }
        // optimizeVertexFetch: vertices in the order the final list first uses them.
        var (renumbered, remap) = MeshoptOptimizers.RenumberByFirstUse(ordered);
        var fetched = new float[remap.Length * stride];
        for (var v = 0; v < remap.Length; v++)
            Array.Copy(welded, remap[v] * stride, fetched, v * stride, stride);
        var finalNumber = new int[count];
        for (var v = 0; v < remap.Length; v++)
            finalNumber[remap[v]] = v;
        return new Result(fetched, remap.Length, renumbered, meshlets, [.. weldedIndices.Select(w => finalNumber[w])]);
    }
}

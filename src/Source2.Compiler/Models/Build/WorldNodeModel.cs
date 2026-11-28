using System.Numerics;

namespace Source2.Compiler.Maps;

/// <summary>
/// What a world node model (<c>worldnodes/*.vmdl_c</c>) holds, before it is
/// written: its buffers, its scene objects and draw calls, and the compile
/// arguments its RED2 records. <see cref="WorldNodeModelTrees"/> turns it into
/// the MDAT, CTRL, RED2 and DATA trees. <see cref="Aggregate"/> marks an
/// aggregate model (<c>agg_*</c>): it has per-draw bounds and meshlets, and
/// three more compile arguments.
/// </summary>
public sealed record WorldNodeModel(
    string Name,
    IReadOnlyList<WorldNodeModel.VertexBuffer> VertexBuffers,
    IReadOnlyList<WorldNodeModel.IndexBuffer> IndexBuffers,
    IReadOnlyList<WorldNodeModel.SceneObject> SceneObjects,
    bool Aggregate,
    int CompileWarnings)
{
    /// <summary>One input layout field of a vertex buffer.</summary>
    public sealed record LayoutField(string Semantic, int SemanticIndex, uint Format, int Offset, string ShaderSemantic);

    /// <summary>
    /// The tools buffers (CTRL m_toolsBuffers): a non-map mesh's streams its material's layout did not take
    /// (<see cref="WorldNodeModels"/>, ModelCompile_MeshInputLayouts' fourth layout), written after its
    /// vertex and index buffers.
    /// </summary>
    public IReadOnlyList<VertexBuffer> ToolsBuffers { get; init; } = [];

    /// <summary>
    /// The model's LOD groups, when its meshes came from a prop loaded with every LOD whose model has switch
    /// distances (WRB_MeshesToModelDoc, rc 0923 1801fee20: the first CMesh's +0x40 count is one or more), else null
    /// (one mesh in every LOD: m_refLODGroupMasks 255, no switch distances, model_lod_count 0).
    /// </summary>
    public LodGroups? Lods { get; init; }

    /// <summary>
    /// <paramref name="Mask"/> is the one mesh set's m_refLODGroupMasks entry, <paramref name="SwitchDistances"/>
    /// m_lodGroupSwitchDistances (one per LOD group; RED2 model_lod_count is their count).
    /// </summary>
    public sealed record LodGroups(byte Mask, IReadOnlyList<float> SwitchDistances);

    /// <summary>A vertex buffer: element count and size, meshopt or raw, its layout.</summary>
    public sealed record VertexBuffer(int Count, int Stride, bool Meshopt, IReadOnlyList<LayoutField> Layout)
    {
        /// <summary>m_bCompressedZSTD: the meshopt bytes Zstd'd again (a tools buffer's, when smaller).</summary>
        public bool Zstd { get; init; }
    }

    /// <summary>An index buffer: element count and size, meshopt or raw, pooled.</summary>
    public sealed record IndexBuffer(int Count, int ElementSize, bool Meshopt, bool Pooled);

    /// <summary>A meshlet: its box packed in the draw's bounds, its culling cone and its ranges.</summary>
    public sealed record Meshlet(uint PackedMin, uint PackedMax, int ConeX, int ConeY, int ConeZ, int ConeCutoff,
                                 int VertexOffset, int TriangleOffset, int VertexCount, int TriangleCount);

    /// <summary>
    /// A draw call. <see cref="VertexEnd"/> is <c>m_nVertexCount</c>: one past the
    /// highest vertex the draw reads, its applied index offset included.
    /// </summary>
    public sealed record Draw(string Material, Vector3 Tint, float UvDensity, int FirstMeshlet, int MeshletCount,
                              int AppliedIndexOffset, int DepthVertexBuffer, int VertexEnd, int StartIndex, int IndexCount,
                              int IndexBufferHandle, IReadOnlyList<int> VertexBufferHandles,
                              bool BakedLightingFromVertexStream, bool NotMatchedToMaterial)
    {
        /// <summary>The draw reads the lightmap (its mesh has a LightmapUV stream: a baked compile).</summary>
        public bool BakedLightingFromLightMap { get; init; }

        /// <summary>
        /// m_bUseCompressedNormalTangent: the draw's mesh has a normal stream. Mako's dev/black_cheap vis objects,
        /// whose merged meshes lost the normal to PrepareForMerge's filter, carry no flag; the makov6_pipeb
        /// objects' position-only depth draws keep it.
        /// </summary>
        public bool CompressedNormalTangent { get; init; } = true;

        /// <summary>
        /// m_flAlpha: CResourceCompilerMesh_AddDrawDescriptors (1802ed7f0) copies the CMesh's tint alpha (+0x160)
        /// as it is when the mesh has a tint (+0x14f), else 1 (Mako's overlay 7527, renderAmt 212: 0.83137256).
        /// </summary>
        public float Alpha { get; init; } = 1f;

        /// <summary>
        /// m_nBaseVertex: the vertex the draw's indices count from. AddDrawDescriptors (1802ed7f0) rebases only a
        /// mesh with m_bUseBaseVertex (CMesh +0x14e), which Step_SplittingMeshWith (180260710) sets on every
        /// aggregate fragment: a draw keeps the current base while its vertex end less the base stays under
        /// 0x10000, else its own first vertex becomes the base. <see cref="AppliedIndexOffset"/> and
        /// <see cref="VertexEnd"/> count from it (Mako's train_steel_walkways_01 aggregates, 94,578 vertices:
        /// base 61,560 from the second draw on, 16-bit indices).
        /// </summary>
        public int BaseVertex { get; init; }
    }

    /// <summary>A scene object: its bounds, draw calls, per-draw bounds and meshlets.</summary>
    public sealed record SceneObject(Vector3 Min, Vector3 Max, IReadOnlyList<Draw> Draws,
                                     IReadOnlyList<(Vector3 Min, Vector3 Max)> DrawBounds, IReadOnlyList<Meshlet> Meshlets);

    /// <summary>
    /// The RED2 argument list, in Valve's order: name, type, default
    /// fingerprint. Every node model sets <c>embedded_map_mesh</c> and
    /// <c>preserve_tangents</c>; an aggregate also sets
    /// <c>embedded_aggregate_mesh</c>, <c>generate_draw_bounds</c> and
    /// <c>generate_meshlets</c> (all 401 models of probe01, cardtest, atixref).
    /// </summary>
    public static readonly (string Name, string Type, long Default)[] ArgumentList =
    [
        ("___OverrideInputData___", "BinaryBlobArg", 0),
        ("create_pooled_vb", "IntArg", 0),
        ("embedded_aggregate_mesh", "IntArg", 0),
        ("embedded_map_mesh", "IntArg", 0),
        ("force_up_to_date_materials", "FloatArg", 0),
        ("generate_draw_bounds", "IntArg", 0),
        ("generate_meshlets", "IntArg", 0),
        ("keep_vertices", "IntArg", 0),
        ("mapbuilder_entity_classname", "StringArg", 0),
        ("meshlets_max_tri_count", "IntArg", 4294967295),
        ("meshlets_max_vertex_count", "IntArg", 4294967295),
        ("preserve_tangents", "IntArg", 0),
    ];

    /// <summary>
    /// A brush entity's model (its class): not an embedded map mesh, tangents
    /// recomputed, and the class's string token as mapbuilder_entity_classname.
    /// </summary>
    public string? EntityClass { get; init; }

    /// <summary>This model's fingerprint for one argument.</summary>
    public long Argument(string name, long fallback) => name switch
    {
        "embedded_map_mesh" or "preserve_tangents" => EntityClass == null ? 1 : 0,
        "mapbuilder_entity_classname" when EntityClass != null => MeshVectors.NameHash(EntityClass),
        "embedded_aggregate_mesh" or "generate_draw_bounds" or "generate_meshlets" => Aggregate ? 1 : 0,
        _ => fallback,
    };
}

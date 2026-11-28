using System.Numerics;
using Source2.Compiler.Io;
using Source2.Compiler.Meshopt;

namespace Source2.Compiler.Maps;

/// <summary>
/// A world node model (<c>worldnodes/*.vmdl_c</c>) from the meshes
/// <see cref="WorldNodeCompile"/> gives one render object or aggregate: its
/// draws, the vertex layout, the packed and meshopt-encoded buffers and the
/// description <see cref="WorldNodeModelTrees"/> writes.
/// <list type="bullet">
/// <item>An aggregate's meshes are its fragments in BuildAggregate's order
/// (180268e80: FUN_180296ed0 on the fragments, FUN_180296c80 on the
/// entries, one comparator): CMesh byte +0x58 ascending, then vertex count
/// descending, then the vertex data by memcmp. Each fragment is one draw;
/// the draws share one vertex buffer and one pooled index buffer, each
/// draw's indices offset by the vertices before it.</item>
/// <item>A render object's meshes are grouped by material in order of first
/// use, a group's meshes appended in order: one draw each.</item>
/// <item>Each draw goes through <see cref="NodeDraw"/> (weld, vertex cache,
/// overdraw, meshlets for an aggregate).</item>
/// <item>The layout lists the draw's streams in mesh order: position
/// (R32G32B32_FLOAT), texcoords (<see cref="NodeDraw.TexcoordFormat"/>),
/// normal with tangent as the packed tangent frame (R32_UINT), per-vertex
/// lighting as <c>color</c> 1 (R16G16B16A16_FLOAT), the rest R8G8B8A8_UNORM.
/// A stream the material's input signature reads takes its D3D semantic
/// and shader semantic; the others keep their mesh name and no semantic.</item>
/// </list>
/// </summary>
public static class WorldNodeModels
{
    /// <summary>Exploration hook (TangentFrameCaptureProbe): each packed NORMAL word with the frame it came from.</summary>
    public static Action<Vector3, Vector4, uint>? ObserveTangentFrame;

    /// <summary>The model and draw being packed, for <see cref="ObserveTangentFrame"/>.</summary>
    [ThreadStatic]
    public static string? ObservedDraw;

    /// <summary>
    /// What a material tells the model: its vertex input signature (INSG
    /// <c>m_elems</c>) and the depth pass's (<c>m_depth_elems</c>). With depth
    /// elements the streams they name make vertex buffer 0, the depth buffer,
    /// and the rest buffer 1.
    /// </summary>
    public sealed record MaterialFacts(IReadOnlyList<Source2ContainerAuthor.MaterialAuthoring.InputSignatureElement> Signature,
                                       IReadOnlyList<Source2ContainerAuthor.MaterialAuthoring.InputSignatureElement> Depth)
    {
        /// <summary>The material's culling bounds terms (<see cref="CullingBounds"/>).</summary>
        public CullingBounds Culling { get; init; } = CullingBounds.None;
    }

    /// <summary>
    /// What CMeshletBuilder_DrawBounds (rc 0923 1803018a0, from CResourceCompilerMesh::AddDrawDescriptors for every
    /// draw) reads of the material: OcclusionCullingBoundsScale and OcclusionCullingBoundsExpand, each a vector
    /// attribute or else a float one on all three axes (CMeshletBuilder_Init 180301650: scale 1, expand 0 without).
    /// The draw's box (CMesh_Bounds at builder +0x104) grows on each side by max(scale - 1, 0) times its extent plus
    /// expand, per axis; that box is the draw's m_drawBounds (generate_draw_bounds) and the one its meshlet boxes pack
    /// against (generate_meshlets), each meshlet's own box grown the same way first (CMeshletBuilder_AddMeshlet
    /// 180304180). CS2's csgo_complex declares the scale as F_OCCLUSION_CULLING_BOUNDS_SCALE ?
    /// g_flOcclusionCullingBoundsScale : F_DEPTH_BIAS ? 1.3 : 1, csgo_environment(_blend) F_OCCLUSION_CULLING_BOUNDS_SCALE
    /// ? the parameter : 1, csgo_vertexlitgeneric F_DEPTH_BIAS ? 1.3 : 1 (ledger 409).
    /// </summary>
    public sealed record CullingBounds(Vector3 Scale, Vector3 Expand)
    {
        /// <summary>No terms: the box as it is.</summary>
        public static readonly CullingBounds None = new(Vector3.One, Vector3.Zero);

        /// <summary>1803018a0's tail: the three pads from the incoming box, then min - pad and max + pad.</summary>
        public (Vector3 Min, Vector3 Max) Apply(Vector3 min, Vector3 max)
        {
            static float Grow(float s) => 0f <= s - 1f ? s - 1f : 0f;
            var x = (Grow(Scale.X) * (max.X - min.X)) + Expand.X;
            var y = (Grow(Scale.Y) * (max.Y - min.Y)) + Expand.Y;
            var z = (Grow(Scale.Z) * (max.Z - min.Z)) + Expand.Z;
            return (new Vector3(min.X - x, min.Y - y, min.Z - z), new Vector3(max.X + x, max.Y + y, max.Z + z));
        }
    }

    /// <summary>A built model: its description, buffer blocks in block order, referenced materials, and each draw's first mesh.</summary>
    public sealed record Built(WorldNodeModel Model, List<(string Type, byte[] Bytes)> Buffers, List<string> References,
                               IReadOnlyList<WorldNodeEntry> DrawSources)
    {
        /// <summary>The vertex buffers before encoding, for comparison.</summary>
        public IReadOnlyList<byte[]> RawVertexBuffers { get; init; } = [];
        /// <summary>Each draw's index in the draws handed to Assemble, in the model's draw order.</summary>
        public IReadOnlyList<int> Order { get; init; } = [];
    }

    // DXGI formats the node models use.
    private const uint R32G32B32A32Float = 2, R32G32B32Float = 6, R16G16B16A16Float = 10, R32G32Float = 16, R8G8B8A8Unorm = 28, R16G16Float = 34, R16G16Unorm = 35, R16G16Snorm = 37, R32Float = 41, R32Uint = 42;

    // CMesh_BuildPackedInputLayout's stream table (181364720, 31 rows of name, index, format at 183014ae8; rc 0923):
    // the format of a stream the layout does not treat by name, first match by name (V_stricmp_fast) and index.
    // Only a name the table lacks takes the count table; a row of format 0 (blendweights, blendindices) is
    // handled after LAB_181364a09, not read, and keeps the measured R8G8B8A8_UNORM (TableFormat returns 0).
    private static readonly (string Name, int Index, uint Format)[] StreamFormats =
    [
        ("position", 0, 6), ("normal", 0, 0), ("normal", 0, 42), ("normal", 0, 0), ("texcoord", 0, 34), ("texcoord", 1, 34),
        ("texcoord", 0, 34), ("texcoord", 1, 34), ("tangent", 0, 0), ("color", 0, 28), ("blendweights", 0, 0), ("blendweights", 0, 0),
        ("blendindices", 0, 0), ("VertexPaintBlendParams", 0, 28), ("VertexPaintBlendParams", 1, 28), ("VertexGenericIntegerData", 0, 42),
        ("OverlayProjectionDirection", 0, 28), ("VertexPaintTintColor", 0, 28), ("FoliageAnimation", 0, 28), ("PivotPaint", 0, 10),
        ("Data_Branch1xy", 0, 34), ("Data_Branch1zBranch2x", 0, 34), ("Data_Branch2yz", 0, 34), ("color", 1, 28), ("texcoord", 2, 41),
        ("texcoord", 3, 35), ("texcoord", 3, 35), ("texcoord", 3, 6), ("texcoord", 6, 6), ("texcoord", 4, 10), ("TanFrameQuat", 0, 42),
    ];

    // Its fallback by component count (183014ec0): none, R32_FLOAT, R32G32_FLOAT, R32G32B32_FLOAT, R32G32B32A32_FLOAT.
    private static readonly uint[] FormatsByCount = [0, R32Float, R32G32Float, R32G32B32Float, R32G32B32A32Float];

    private static uint TableFormat(string name, int index, int count)
    {
        foreach (var (n, i, f) in StreamFormats)
            if (i == index && Io.Tier0Strings.EqualsIgnoreCase(n, name))
                return f;
        return count < 5 ? FormatsByCount[count] : 0;
    }

    // A draw before packing: material, built geometry, stream layout and its source facts.
    private sealed record DrawInput(string Material, NodeDraw.Result Geometry, int Stride, IReadOnlyList<WrbMeshEntry.Stream> Streams, WrbMeshEntry Facts)
    {
        /// <summary>Each stream's first float ("name:index"), when the streams are not laid out in list order.</summary>
        public Dictionary<string, int>? Offsets { get; init; }
        /// <summary>
        /// A prop aggregate's draw: the welded vertices' normal and tangent are
        /// normalised once more as they are packed (CompressTangentFrame's inputs,
        /// capture_tangentframe.py on atixref), after the weld, which sees them raw.
        /// </summary>
        public bool RenormaliseFrame { get; init; }
    }

    /// <param name="mapMesh">embedded_map_mesh: the model compiler splits the depth stream (FUN_1802f9cc0: with SplitDepthStream, not pooled) and compresses texcoords (ModelCompile_BuildDrawSets) only for a map mesh; a brush entity's model keeps one buffer and float texcoords.</param>
    /// <param name="layout">The signature the layout follows, when not the first draw's material's.</param>
    /// <param name="preserveTangents">The compile's preserve_tangents argument: 1 for a world node model (WRB_CompileNodeModel),
    /// 0 for a .vmdl, whose meshes ModelCompile_WeldMesh (1803447d0) always hands CMesh_ComputeTangents.</param>
    public static Built Build(string name, IReadOnlyList<WorldNodeEntry> meshes, bool aggregate, Func<string, MaterialFacts> material, bool mapMesh = true,
                              MaterialFacts? layout = null, bool preserveTangents = true)
    {
        // A world node's meshes reach the model compile through WRB_MeshesToModelDoc's round trip (DmeCopy);
        // a brush entity's do not: atixref's 144 entity models are Valve's without it, 15 of them differ with it.
        // AddDrawDescriptors (1802ed7f0) splits the depth stream only with gameinfo MeshCompiler/SplitDepthStream
        // (GetGameInfoBool, default false); off is not ported.
        if (mapMesh && !Compiling.GameInfo.Bool("ResourceCompiler/MeshCompiler/SplitDepthStream", false))
            throw new NotSupportedException("gameinfo MeshCompiler/SplitDepthStream off (1802ed7f0 keeps one stream) is not ported");
        // ModelCompile_BuildDrawSets (1802f69f0) registers each draw's shader input signature as a RED2 special
        // dependency ("Mesh Compiler Shader Input Signature", insg_hash) only with gameinfo
        // MeshCompiler/RegisterInputSignatureSpecialDependency (GetGameInfoBool, default false; CS2 has none): not ported.
        if (Compiling.GameInfo.Bool("ResourceCompiler/MeshCompiler/RegisterInputSignatureSpecialDependency", false))
            throw new NotSupportedException("gameinfo MeshCompiler/RegisterInputSignatureSpecialDependency (1802f69f0's insg_hash dependencies) is not ported");
        // ModelCompile_BuildDrawSets' check (1802fb130): with gameinfo SceneSystem/ComputeShaderSkinning (GetGameInfoBool,
        // default false; CS2 1), unless RenderSystem/VulkanOnly and VulkanRequireDescriptorIndexing are both on, a model
        // of more than 0x80000 vertices whose draw meshes are skinned (a blendindices stream, 1812e1360) fails the
        // compile: "Mesh is too large and uses GPU Animated Vertex Cache". So does ours.
        if (Compiling.GameInfo.Bool("SceneSystem/ComputeShaderSkinning", false)
            && !(Compiling.GameInfo.Bool("RenderSystem/VulkanOnly", false) && Compiling.GameInfo.Bool("RenderSystem/VulkanRequireDescriptorIndexing", false))
            && meshes.Sum(e => e.Stride > 0 ? e.Vertices.Length / e.Stride : 0) > 0x80000
            && meshes.Any(e => e.Facts.Streams.Any(st => st.Name.Equals("blendindices", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException($"{name}: Mesh is too large and uses GPU Animated Vertex Cache (more than 0x80000 skinned vertices, 1802fb130)");
        WorldNodeEntry Copy(WorldNodeEntry e) => mapMesh ? DmeCopy(e) : e;
        var groups = aggregate ? FragmentOrder(meshes).Select(e => new List<WorldNodeEntry> { ModelTangents(Copy(e), preserveTangents) }).ToList()
                               : ByMaterial([.. meshes.Select(e => ModelTangents(Copy(e), preserveTangents))]);
        var draws = new List<DrawInput>();
        foreach (var g in groups)
        {
            var (vertices, indices) = Append(g);
            var first = g[0];
            var streams = WeldStreams(first.Facts.Streams);
            var position = streams.First(s => s.Name == "position").First;
            var cone = NodeDraw.ConeWeight((first.Facts.Attributes & 0x100000000) != 0);
            // S2C_DUMP_DRAW=<file>|<material substring>: the draw's NodeDraw input as a JSON line (diagnostics).
            if (Environment.GetEnvironmentVariable("S2C_DUMP_DRAW")?.Split('|') is [var dumpFile, var dumpMaterial]
                && first.Material.Contains(dumpMaterial, StringComparison.OrdinalIgnoreCase))
                File.AppendAllLines(dumpFile, [System.Text.Json.JsonSerializer.Serialize(new
                {
                    model = name, material = first.Material, stride = first.Stride, vertices = vertices.Length / first.Stride,
                    streams = streams.Select(s => new { name = s.Name, first = s.First, count = s.Count }),
                    data = string.Concat(vertices.Select(v => BitConverter.SingleToUInt32Bits(v).ToString("x8"))), indices,
                })]);
            draws.Add(new DrawInput(first.Material, NodeDraw.Build(vertices, first.Stride, position, indices, streams, aggregate, cone, mapMesh),
                                    first.Stride, first.Facts.Streams, first.Facts));
        }

        // A given layout replaces the signature only: the culling terms stay the draw's own material's.
        var built = Assemble(name, draws, aggregate, d => layout is { } l ? l with { Culling = material(d.Material).Culling } : material(d.Material),
                             mapMesh, null, Warnings(draws, material));
        // An aggregate's fragments carry no switch distances (its LODs are the node's m_lodSetups); a brush
        // entity's model does not go through WRB_MeshesToModelDoc.
        var lods = !aggregate && mapMesh && meshes.Count > 0 ? LodGroupsOf(name, meshes) : null;
        return built with { Model = built.Model with { Lods = lods }, DrawSources = [.. built.Order.Select(i => groups[i][0])] };
    }

    /// <summary>
    /// The LOD groups of a render object's model. WRB_MeshesToModelDoc (rc 0923 1801fee20) gathers the
    /// (CMesh, int) pairs into mesh sets ("meshSet_%i") keyed by the CMesh's LOD mask (+0x58), read only when the
    /// first CMesh's switch distance count (+0x40) is one or more, else 0, and the pair's int, which
    /// CompileInstanced (18026ed20, from 18026f2bd) sets from the entry's attributes (+0x1b0 bit 37: 1, else bit 38:
    /// 2, else 0; the other object makers, 18026c498 and 18026e9c0, test the same bits, not read). It makes one LOD group node per switch distance of the first CMesh, the node's
    /// threshold that distance (181448d40), and adds to group i every mesh set whose mask has bit i. The ModelDoc
    /// compile (18032cbe0) then gives each mesh the groups it is in as its m_refLODGroupMasks entry, forces group
    /// 0's threshold to 0, raises a threshold below the one before it to it, writes the thresholds as
    /// m_lodGroupSwitchDistances and model_lod%d_switch_threshold (groups 1 on) and their count as
    /// model_lod_count (+0x44c).
    /// Refused here (each is a compile warning or a ModelDoc layout not ported): more than one mesh set, a set
    /// whose int is not 0 (a child node with +0xdc = the int, 1814e38a0), one LOD group ("Only a single LOD
    /// group specified, ignoring"), more than eight ("Too Many LOD Groups"), a mesh in none of the groups
    /// ("never be visible"), thresholds out of order or equal ("must be increasing").
    /// </summary>
    internal static WorldNodeModel.LodGroups? LodGroupsOf(string name, IReadOnlyList<WorldNodeEntry> meshes)
    {
        static int PairInt(ulong attributes) => (attributes & 0x2000000000) != 0 ? 1 : (attributes & 0x4000000000) != 0 ? 2 : 0;
        var distances = meshes[0].Facts.MeshFloats;
        var lodded = distances.Count >= 1;
        var sets = meshes.Select(m => (Mask: lodded ? m.Facts.Mesh58 : (byte)0, Int: PairInt(m.Facts.Attributes))).Distinct().ToList();
        if (sets.Count > 1)
            throw new NotSupportedException($"{name}: meshes in {sets.Count} mesh sets (LOD masks or attribute bits 37/38 differ; WRB_MeshesToModelDoc 1801fee20) are not ported");
        if (sets[0].Int != 0)
            throw new NotSupportedException($"{name}: a mesh set with attribute bit {(sets[0].Int == 1 ? 37 : 38)} (WRB_MeshesToModelDoc's node +0xdc) is not ported");
        if (!lodded)
            return null;
        var count = distances.Count;
        if (count == 1 || count > 8)
            throw new NotSupportedException($"{name}: {count} LOD groups (a ModelDoc compile warning, 18032cbe0) are not ported");
        var mask = (byte)(sets[0].Mask & ((1 << count) - 1));
        if (mask == 0)
            throw new NotSupportedException($"{name}: a mesh in none of its {count} LOD groups (a ModelDoc compile warning, 18032cbe0) is not ported");
        var thresholds = new float[count];
        for (var i = 1; i < count; i++)
        {
            if (!(distances[i] > thresholds[i - 1]))
                throw new NotSupportedException($"{name}: LOD switch distances not increasing (a ModelDoc compile warning, 18032cbe0) are not ported");
            thresholds[i] = distances[i];
        }
        return new WorldNodeModel.LodGroups(mask, thresholds);
    }

    /// <summary>One draw of a static prop aggregate: its material, its geometry as built, the floats a vertex, its streams and its material's attribute bits.</summary>
    public sealed record PropAggregateDraw(string Material, NodeDraw.Result Geometry, int Stride, IReadOnlyList<Physics.MeshWeld.Stream> Streams, ulong Attributes);

    /// <summary>
    /// A static prop aggregate (<c>agg_prop</c>, the map compiler's NodePropAggregates):
    /// its draws as built, in model space, the streams laid out position,
    /// texcoord, texcoord 1, normal, colour (atixref's 171 agg_prop layouts),
    /// texcoords in the run's formats (<paramref name="texcoordFormats"/>, one per texcoord index).
    /// </summary>
    public static Built BuildPropAggregate(string name, IReadOnlyList<PropAggregateDraw> aggregateDraws, IReadOnlyList<string> texcoordFormats,
                                           Func<string, MaterialFacts> material)
    {
        var draws = aggregateDraws.Select(d =>
        {
            var source = d.Streams;
            // PrepareForMerge's filter by the material's inputs, then the layout order: the six
            // standard streams, then WRB_LoadPropMeshes' extra ones in their order.
            var kept = MaterialStreams.Kept(source, MaterialStreams.Inputs(material(d.Material).Signature.Select(x => x.Semantic)), false).ToHashSet();
            var order = new[] { 0, 3, 5, 1, 2, 4 }.Concat(Enumerable.Range(6, source.Count - 6)).Where(kept.Contains).Select(i => source[i]).ToList();
            var streams = order.Select(x => new WrbMeshEntry.Stream(x.Name, x.Name == "texcoord" && x.First == 16 ? 1 : 0, x.Count, 0, x.Type)).ToList();
            var offsets = order.Zip(streams).ToDictionary(z => $"{z.Second.Name}:{z.Second.Index}", z => z.First.First, StringComparer.OrdinalIgnoreCase);
            return new DrawInput(d.Material, d.Geometry, d.Stride, streams,
                                 new WrbMeshEntry { Material = d.Material, Attributes = d.Attributes, Field28 = Vector4.One, Streams = streams }) { Offsets = offsets, RenormaliseFrame = true };
        }).ToList();
        uint Format(string f) => f switch { "R32G32_FLOAT" => R32G32Float, "R16G16_SNORM" => R16G16Snorm, _ => R16G16Float };
        return Assemble(name, draws, true, d => material(d.Material), true, index => Format(texcoordFormats[index]), Warnings(draws, material));
    }

    // A draw whose material the game lacks is a compile warning (cardtest's teleport02 models: 1). RED2's
    // compile_warnings is whether the compile warned at all (CModelDocCompileInstance_CompilePhysics 18032e3e0:
    // vf 8 != 0), 1 however many materials are missing.
    private static int Warnings(List<DrawInput> draws, Func<string, MaterialFacts> material)
        => draws.Any(d => material(d.Material).Signature.Count == 0) ? 1 : 0;

    // factsOf: each draw's own material (ModelCompile_MeshInputLayouts 1802f5680 lays out every mesh
    // with its material's signature and depth list: atixref's glass beside window wood keeps one buffer).
    private static Built Assemble(string name, List<DrawInput> draws, bool aggregate, Func<DrawInput, MaterialFacts> factsOf, bool mapMesh, Func<int, uint>? texcoordFormat,
                                  int warnings = 0)
    {
        // Draw sets: draws whose input layout matches share vertex buffers and an
        // index buffer (InputLayout_MatchSignature, 181363de0), in first-draw order;
        // probe01's no-vis cb_mesh holds two (with and without PerVertexLighting).
        var sets = new List<(List<Slot> Slots, List<DrawInput> Draws)>();
        foreach (var d in draws)
        {
            var facts = factsOf(d);
            var slots = Layout([d], mapMesh ? facts : facts with { Depth = [] }, aggregate, mapMesh, texcoordFormat);
            // A NoCollapse mesh (+0x14c) without PackToSharedVB (+0x14d) takes a set of its own in a
            // second list (1802f69f0's else branch, 1802fcd90): atixref's nomerge objects, one vertex
            // buffer per draw. That list's sets come first, the shared sets after (1802fcea0, 1802fde10).
            // The sets match on the layouts before WRB_CompressTexcoordsToSnorm, which then runs once per
            // set over all its meshes (1802f69f0: the match, then 1802f6840 per set): a draw whose texcoords
            // fit [-1, 1] joins a set whose others do not, and the set keeps R16G16_FLOAT (atixref's
            // agg_nomerge_hr_metal_grating_001_0, one buffer).
            var set = d.Facts.NoCollapse ? -1 : sets.FindIndex(x => !x.Draws[0].Facts.NoCollapse
                && Uncompressed(x.Slots).SequenceEqual(Uncompressed(slots)));
            if (set < 0)
                sets.Add((slots, [d]));
            else
                sets[set].Draws.Add(d);
        }
        for (var k = 0; k < sets.Count; k++)
            if (sets[k].Draws.Count > 1)
            {
                var facts = factsOf(sets[k].Draws[0]);
                sets[k] = (Layout(sets[k].Draws, mapMesh ? facts : facts with { Depth = [] }, aggregate, mapMesh, texcoordFormat), sets[k].Draws);
            }
        var vertexBuffers = new List<WorldNodeModel.VertexBuffer>();
        var indexBuffers = new List<WorldNodeModel.IndexBuffer>();
        var buffers = new List<(string Type, byte[] Bytes)>();
        var raw = new List<byte[]>();
        var described = new Dictionary<DrawInput, WorldNodeModel.Draw>(ReferenceEqualityComparer.Instance);
        var drawBounds = new Dictionary<DrawInput, (Vector3, Vector3)>(ReferenceEqualityComparer.Instance);
        var meshlets = new List<WorldNodeModel.Meshlet>();
        var toolsBuffers = new List<(WorldNodeModel.VertexBuffer Buffer, byte[] Bytes)>();
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        sets = [.. sets.Where(x => x.Draws[0].Facts.NoCollapse), .. sets.Where(x => !x.Draws[0].Facts.NoCollapse)];
        foreach (var (slots, setDraws) in sets)
        {
            // The depth pass reads buffer 0 whenever the material has a depth list, split
            // or not (atixref's inferno_fountain: one buffer, index 0); without one, 255.
            var bufferCount = slots.Max(l => l.Buffer) + 1;
            var firstBuffer = vertexBuffers.Count;
            int[] handles = [.. Enumerable.Range(firstBuffer, bufferCount)];
            var strides = Enumerable.Range(0, bufferCount).Select(b => slots.Where(l => l.Buffer == b).Sum(f => FormatSize(f.Field.Format))).ToArray();
            var totalVertices = setDraws.Sum(d => d.Geometry.VertexCount);
            var vbs = strides.Select(st => new byte[totalVertices * st]).ToArray();
            var ib = new List<uint>();
            var vertexBase = 0;
            // An aggregate's draws rebase (UseBaseVertex, see WorldNodeModel.Draw.BaseVertex): 1802ed7f0's
            // test (count - base) + offset < 0x10000 keeps the base, else the draw starts a new one.
            var baseVertex = 0;
            foreach (var d in setDraws)
            {
                var g = d.Geometry;
                if (aggregate && (g.VertexCount - baseVertex) + vertexBase >= 0x10000)
                    baseVertex = vertexBase;
                var offsets = d.Offsets ?? StreamOffsets(d.Streams);
                if (ObserveTangentFrame is not null)
                    ObservedDraw = $"{name}|{d.Material}{(d.RenormaliseFrame ? "|renormalised" : "")}";
                for (var b = 0; b < bufferCount; b++)
                    for (var v = 0; v < g.VertexCount; v++)
                        Pack(vbs[b].AsSpan((vertexBase + v) * strides[b], strides[b]), g.Vertices.AsSpan(v * d.Stride, d.Stride), offsets, slots.Where(l => l.Buffer == b), d.RenormaliseFrame);
                var positions = Positions(g, d.Stride, offsets["position:0"]);
                var (dmin, dmax) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                foreach (var i in g.Indices)
                    (dmin, dmax) = (Vector3.Min(dmin, positions[i]), Vector3.Max(dmax, positions[i]));
                (min, max) = (Vector3.Min(min, dmin), Vector3.Max(max, dmax));
                // The draw's box as CMeshletBuilder_DrawBounds leaves it (the model's own box keeps the plain one).
                (dmin, dmax) = factsOf(d).Culling.Apply(dmin, dmax);
                drawBounds[d] = (dmin, dmax);
                var startIndex = ib.Count;
                var firstMeshlet = meshlets.Count;
                if (aggregate)
                    foreach (var m in g.Meshlets)
                    {
                        var idx = g.Indices.AsSpan(m.TriangleOffset * 3, m.TriangleCount * 3);
                        var (mmin, mmax) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                        foreach (var i in idx)
                            (mmin, mmax) = (Vector3.Min(mmin, positions[i]), Vector3.Max(mmax, positions[i]));
                        // CMeshletBuilder_AddMeshlet (180304180) grows the meshlet's box by the same terms before packing.
                        (mmin, mmax) = factsOf(d).Culling.Apply(mmin, mmax);
                        var (pmin, pmax) = MeshletBounds.Pack(dmin, dmax, mmin, mmax);
                        var c = (d.Facts.Attributes & 0x100000000) != 0 ? MeshletBounds.Cone(positions, idx) : (0, 0, 0, 0);
                        // The count leaves out the padding triangle (last, last, last).
                        var padded = idx.Length >= 6 && idx[^1] == idx[^2] && idx[^2] == idx[^3];
                        meshlets.Add(new WorldNodeModel.Meshlet(pmin, pmax, c.Item1, c.Item2, c.Item3, c.Item4, vertexBase,
                                                                (startIndex / 3) + m.TriangleOffset, m.VertexCount, m.TriangleCount - (padded ? 1 : 0)));
                    }
                ib.AddRange(g.Indices.Select(i => (uint)(i + vertexBase - baseVertex)));
                var uv = TexcoordValues(g, d.Stride, offsets);
                var density = uv == null ? 0f : UvDensity.Compute(positions, uv, g.DensityIndices ?? g.Indices);
                // S2C_DUMP_UVD=<file>|<model substring>: each draw's density inputs, per index as
                // capture_uvdensity.py writes Valve's (diagnostics).
                if (uv != null && Environment.GetEnvironmentVariable("S2C_DUMP_UVD")?.Split('|') is [var dumpFile, var dumpModel]
                    && name.Contains(dumpModel, StringComparison.Ordinal))
                    using (var dump = new FileStream(dumpFile, FileMode.Append))
                    {
                        dump.Write(BitConverter.GetBytes(g.Indices.Length));
                        dump.Write(new byte[16]);
                        foreach (var i in g.Indices)
                        {
                            foreach (var x in new[] { positions[i].X, positions[i].Y, positions[i].Z, uv[i].X, uv[i].Y })
                                dump.Write(BitConverter.GetBytes(x));
                        }
                    }
                // An aggregate's draws are white (all 311 of atixref's list aggregate draws): the entry's
                // tint rides on its fragment in the .vwnod and no CMesh_SetTint gives it to the mesh. An
                // overlay's mesh is tinted by the projector itself (181362050), so its aggregate draw takes
                // that (Mako's offseclight_custom; AddDrawDescriptors 1802ed7f0 reads the CMesh's tint).
                var tint = aggregate ? (d.Facts.DebugColor ? DrawTint(d.Facts with { Field28 = Vector4.One }) : Vector4.One) : DrawTint(d.Facts);
                described[d] = new WorldNodeModel.Draw(d.Material, new Vector3(tint.X, tint.Y, tint.Z), density, firstMeshlet, meshlets.Count - firstMeshlet,
                    vertexBase - baseVertex, bufferCount > 1 || (mapMesh && factsOf(d).Depth.Count > 0) ? 0 : 255, vertexBase + g.VertexCount - baseVertex, startIndex, g.Indices.Length, indexBuffers.Count, handles,
                    d.Streams.Any(s => s.Name.Equals("PerVertexLighting", StringComparison.OrdinalIgnoreCase)),
                    // A field the material has no input for (atixref's milwall001 object keeps
                    // VertexPaintTintColor and VertexPaintBlendParams) marks the draw unmatched;
                    // the baked lighting streams (COLOR1, the lightmap's texcoord 3) do not
                    // (probe01, ze_hold_em_p).
                    slots.Any(l => l.Field.ShaderSemantic.Length == 0 && !l.Stream.StartsWith("PerVertexLighting:", StringComparison.OrdinalIgnoreCase)
                                   && !l.Stream.StartsWith("LightmapUV:", StringComparison.OrdinalIgnoreCase)))
                {
                    BakedLightingFromLightMap = d.Streams.Any(s => s.Name.Equals("LightmapUV", StringComparison.OrdinalIgnoreCase)),
                    CompressedNormalTangent = d.Streams.Any(s => s.Name.Equals("normal", StringComparison.OrdinalIgnoreCase)),
                    // The tint's alpha, not gamma-expanded (1802ed7f0 copies CMesh +0x160 as it is); 1 untinted.
                    Alpha = tint.W,
                    BaseVertex = baseVertex,
                };
                vertexBase += g.VertexCount;
            }
            // The index buffer (1802ed800): 4-byte elements once any index passes 0xffff, and the codec's
            // output (m_bMeshoptCompressed) kept only when smaller than the raw indices.
            // Each codec only with its gameinfo switch: KeyValues GetInt ResourceCompiler/MeshCompiler/EncodeIndexBuffer
            // (1802ec940) and EncodeVertexBuffer (1802ec350), default 0; the vertex codec's EncodeVertexBufferVersion
            // (GetGameInfoInt default 0) and EncodeVertexBufferLevel (default 3).
            var elementSize = ib.Any(i => i > 0xffff) ? 4 : 2;
            var encodeIndices = Compiling.GameInfo.Int("ResourceCompiler/MeshCompiler/EncodeIndexBuffer", 0) != 0;
            var encodeVertices = Compiling.GameInfo.Int("ResourceCompiler/MeshCompiler/EncodeVertexBuffer", 0) != 0;
            var vertexVersion = Compiling.GameInfo.Int("ResourceCompiler/MeshCompiler/EncodeVertexBufferVersion", 0);
            var vertexLevel = Compiling.GameInfo.Int("ResourceCompiler/MeshCompiler/EncodeVertexBufferLevel", 3);
            var ibBytes = encodeIndices ? MeshoptEncoder.EncodeIndexBuffer(ib.ToArray()) : [];
            var ibMeshopt = encodeIndices && ibBytes.Length < ib.Count * elementSize;
            if (!ibMeshopt)
                ibBytes = elementSize == 2 ? [.. ib.SelectMany(i => BitConverter.GetBytes((ushort)i))] : [.. ib.SelectMany(i => BitConverter.GetBytes(i))];
            for (var b = 0; b < bufferCount; b++)
            {
                // The vertex buffer (1802ed210) likewise: encoded when there are vertices, and the encoding kept
                // only when smaller than count x stride (cobblestone_ground_large_1's 1256-byte normal buffer
                // encodes to 1256 and is stored raw).
                var vbBytes = encodeVertices && totalVertices > 0 ? MeshoptEncoder.EncodeVertexBuffer(vbs[b], totalVertices, strides[b], vertexLevel, vertexVersion) : [];
                var vbMeshopt = encodeVertices && vbBytes.Length > 0 && vbBytes.Length < totalVertices * strides[b];
                vertexBuffers.Add(new WorldNodeModel.VertexBuffer(totalVertices, strides[b], vbMeshopt, [.. slots.Where(l => l.Buffer == b).Select(l => l.Field)]));
                buffers.Add(("MVTX", vbMeshopt ? vbBytes : vbs[b]));
                raw.Add(vbs[b]);
            }
            indexBuffers.Add(new WorldNodeModel.IndexBuffer(ib.Count, elementSize, ibMeshopt, aggregate));
            buffers.Add(("MIDX", ibBytes));
            if (!mapMesh && factsOf(setDraws[0]).Signature.Count > 0 && ToolsLayout(setDraws[0], slots) is { Count: > 0 } toolSlots)
            {
                var stride = toolSlots.Sum(f => FormatSize(f.Field.Format));
                var tb = new byte[totalVertices * stride];
                var at = 0;
                foreach (var d in setDraws)
                {
                    var offsets = d.Offsets ?? StreamOffsets(d.Streams);
                    for (var v = 0; v < d.Geometry.VertexCount; v++)
                        Pack(tb.AsSpan((at + v) * stride, stride), d.Geometry.Vertices.AsSpan(v * d.Stride, d.Stride), offsets, toolSlots);
                    at += d.Geometry.VertexCount;
                }
                var tbBytes = encodeVertices && totalVertices > 0 ? MeshoptEncoder.EncodeVertexBuffer(tb, totalVertices, stride, vertexLevel, vertexVersion) : [];
                var tbMeshopt = encodeVertices && tbBytes.Length > 0 && tbBytes.Length < totalVertices * stride;
                // The tools buffer is written with WriteVertexBuffer's Zstd byte set (rc 0923 1802ef89b: layout 3, byte 1;
                // 1802ec350): the meshopt bytes, when they were kept, go through ZSTD_compress at ZSTD_maxCLevel and the
                // result is kept when smaller (Mako's cable: 24 bytes, m_bCompressedZSTD).
                var tbZstd = false;
                if (tbMeshopt && ZstdCompress(tbBytes) is { } packed && packed.Length < tbBytes.Length)
                    (tbBytes, tbZstd) = (packed, true);
                toolsBuffers.Add((new WorldNodeModel.VertexBuffer(totalVertices, stride, tbMeshopt, [.. toolSlots.Select(l => l.Field)]) { Zstd = tbZstd },
                                  tbMeshopt ? tbBytes : tb));
            }
        }
        foreach (var (_, bytes) in toolsBuffers)
            buffers.Add(("MVTX", bytes));
        // The draws set by set (ModelCompile_BuildDrawSets 1802f69f0 appends each mesh to the first
        // 400-byte set whose layouts match, and the sets' meshes are compiled set by set): atixref's
        // blocklight8 and 10 shadow objects end with their second vertex buffer's draw.
        var ordered = sets.SelectMany(s => s.Draws).ToList();
        var model = new WorldNodeModel(name, vertexBuffers, indexBuffers,
            [new WorldNodeModel.SceneObject(min, max, [.. ordered.Select(d => described[d])], aggregate ? [.. ordered.Select(d => drawBounds[d])] : [], meshlets)],
            aggregate, warnings) { ToolsBuffers = [.. toolsBuffers.Select(t => t.Buffer)] };
        return new Built(model, buffers, [.. draws.Select(d => d.Material).Distinct(StringComparer.OrdinalIgnoreCase)], [])
        {
            RawVertexBuffers = [.. raw], Order = [.. ordered.Select(d => draws.IndexOf(d))],
        };
    }

    /// <summary>
    /// A render object draw's m_vTintColor: AddDrawDescriptors (1802ed7f0) writes
    /// V_powf(c, 2.2) of each of the CMesh's tint (+0x154) when its UseTintColor
    /// (+0x14f) is set, else white. CMesh_SetTint (1812e5580) sets both: the
    /// overlay projector (181362050) with the overlay's tint, and GroupRenderObjects
    /// (18026c150), the vis merger (18026e9c0) and CompileInstanced (18026ed20)
    /// with the entry's +0x28 when it is not (1, 1, 1, 1).
    /// </summary>
    private static Vector4 DrawTint(WrbMeshEntry e)
    {
        static Vector4 Pow(Vector4 c) => new(MathF.Pow(c.X, 2.2f), MathF.Pow(c.Y, 2.2f), MathF.Pow(c.Z, 2.2f), c.W);
        if (e.DebugColor)
            return Pow(e.DebugColorValue);
        return e.Field28 != Vector4.One ? Pow(e.Field28) : Vector4.One;
    }

    // Step_SplittingMeshWith (180260710, WRB_BuildAggregate's only call, 180268ef5) welds each fragment's CMesh
    // (CMesh_Weld with 0; a tangent still joins within 0.001 per component, 1812d80c0), then runs the tangent check
    // (1812e1450) on the welded mesh and, when it fails, CMesh_ComputeTangents (1812db920) with its split list, whose
    // vertex copies go to the group's entries ("Computing tangents mesh %i, %i v -> %i"). A weld can leave a tangent
    // off unit length (atixref: brick02's 243-vertex fragment, |t|^2 0.9927 at vertex 236; A.14 capture), so
    // Valve recomputes it here, before the DmeMesh round trip renormalises (ledger 253).
    // BuildAggregate then sorts: +0x58 ascending (0 for a map mesh, the LOD mask of a baked LOD prop's), welded vertex
    // count descending, then memcmp of the vertices.
    private static List<WorldNodeEntry> FragmentOrder(IReadOnlyList<WorldNodeEntry> meshes)
    {
        // A welded fragment of 0xffe0 vertices or more is cut (AggregateSplit, ledger 404): each piece the entry
        // with its mesh replaced, in piece order where the fragment stood (a map mesh entry is its own group).
        var welded = meshes.SelectMany(e =>
        {
            var (v, i) = Physics.MeshWeld.Weld(e.Vertices, e.Stride, e.Indices, WeldStreams(e.Facts.Streams), 0f, true);
            var w = ModelTangents(e with { Vertices = v, Indices = i });
            if (!AggregateSplit.Cuts(w.Vertices.Length / w.Stride))
                return (IEnumerable<WorldNodeEntry>)[w];
            return AggregateSplit.Pieces(w.Vertices, w.Stride, w.Indices).Select(piece =>
            {
                var (pv, pi) = AggregateSplit.Subset(w.Vertices, w.Stride, AggregateSplit.Corners(w.Indices, piece));
                return w with { Vertices = pv, Indices = pi };
            });
        }).ToArray();
        MsvcSort.Sort(welded, (a, b) =>
        {
            // CMesh +0x58 ascending first: 0 for a map mesh, a baked LOD prop's LOD mask (ledger 318).
            if (a.Facts.Mesh58 != b.Facts.Mesh58)
                return a.Facts.Mesh58 < b.Facts.Mesh58;
            var (na, nb) = (a.Vertices.Length / a.Stride, b.Vertices.Length / b.Stride);
            if (na != nb)
                return nb <= na;
            var sa = System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.Vertices.AsSpan());
            var sb = System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.Vertices.AsSpan());
            return sa[..Math.Min(sa.Length, sb.Length)].SequenceCompareTo(sb[..Math.Min(sa.Length, sb.Length)]) < 0;
        });
        return [.. welded];
    }

    // The model compile's CMesh -> DmeMesh -> CMesh round trip: WRB_MeshesToModelDoc, then DmeMeshToCMeshes
    // hands DmeMeshToCMesh (180d47b90, called at 180d478db) its matrix with scale 1. DmeMeshToCMesh flags a stream whose
    // name contains (V_stristr, in this order) position, bentnormal or normal, else not speed, balance or
    // wrinkle and contains tangentu, tangentv or tangent; 180d46590 copies a flagged stream that is not the
    // position by Matrix3x4_Rotate, then a three-float one is renormalised unless its CMesh stream's byte
    // +0x1c is set (0 on map meshes, WrbMeshEntry.Stream) and a four-float one always, w kept (ledger 251).
    // atixref: the model compile's matrix is the identity (capture_aggstreams.py --dump tangent: our bits at
    // WRB_MeshesToModelDoc, Valve's at DmeMeshToCMesh's exit; every zero +0 after it).
    // The first position-named stream is the position (bVar53: its index is local_3a0) and takes the
    // translate path; a later one is copied as a direction.
    internal static bool DmeDirection(string name)
    {
        if (name.ContainsAscii("position") || name.ContainsAscii("bentnormal") || name.ContainsAscii("normal"))
            return true;
        if (name.ContainsAscii("speed") || name.ContainsAscii("balance") || name.ContainsAscii("wrinkle"))
            return false;
        return name.ContainsAscii("tangent");
    }

    private static WorldNodeEntry DmeCopy(WorldNodeEntry e)
    {
        var at = 0;
        var position = false;
        var directions = new List<int>();
        foreach (var x in e.Facts.Streams)
        {
            var first = !position && x.Name.ContainsAscii("position");
            position |= first;
            if (!first && (x.Count == 3 || x.Count == 4) && DmeDirection(x.Name))
                directions.Add(at);
            at += x.Count;
        }
        if (directions.Count == 0)
            return e;
        var v = (float[])e.Vertices.Clone();
        for (var b = 0; b + e.Stride <= v.Length; b += e.Stride)
            foreach (var first in directions)
            {
                var d = MeshVectors.Copy(new Vector3(v[b + first], v[b + first + 1], v[b + first + 2]));
                (v[b + first], v[b + first + 1], v[b + first + 2]) = (d.X, d.Y, d.Z);
            }
        return e with { Vertices = v };
    }

    // The mesh compile's tangents (180344980 -> ModelCompile_WeldMesh 1803447d0, before the merge). A
    // world node model compiles with preserve_tangents 1 (WRB_CompileNodeModel's argument block, written
    // by 18020be10), so a mesh keeps its tangents when 1812e1450 accepts them: its first "tangent" stream
    // of four floats has w = +-1 and |t|^2 within 0.001 of 1, or 0, at every vertex. Otherwise
    // CMesh_ComputeTangents (1812db920, UseMikkTSpace on): a missing tangent stream is appended after the
    // others (type 0x2b), each corner gets the generator's tangent (MeshTangents), a vertex takes its first
    // corner's, and a later corner whose tangent differs (|dx|, |dy| or |dz| >= 1e-4, or w) gets a copy of
    // the vertex appended to the mesh. The 1e-7 weld that follows is NodeDraw's. atixref: a material that
    // reads no tangent loses the stream to PrepareForMerge's filter, so Valve recomputes it here.
    private static WorldNodeEntry ModelTangents(WorldNodeEntry e, bool preserve = true)
    {
        var streams = e.Facts.Streams;
        int Offset(Func<WrbMeshEntry.Stream, bool> match)
        {
            var at = 0;
            foreach (var x in streams)
            {
                if (match(x))
                    return at;
                at += x.Count;
            }
            return -1;
        }
        var stride = e.Stride;
        var count = e.Vertices.Length / stride;
        var tangentAt = Offset(x => x.Name.ContainsAscii("tangent") && x.Count == 4);
        if (preserve && tangentAt >= 0 && Enumerable.Range(0, count).All(v =>
            {
                var at = (v * stride) + tangentAt;
                var w = e.Vertices[at + 3];
                var len = (e.Vertices[at] * e.Vertices[at]) + (e.Vertices[at + 1] * e.Vertices[at + 1]) + (e.Vertices[at + 2] * e.Vertices[at + 2]);
                return (w == 1f || w == -1f) && (MathF.Abs(len - 1f) < 0.001f || len == 0f);
            }))
            return e;
        var position = Offset(x => x.Name.ContainsAscii("position") && x.Count == 3);
        var normal = Offset(x => x.Name.ContainsAscii("norm") && x.Count == 3);
        var tex = Offset(x => x.Name.ContainsAscii("tex") && x.Count == 2);
        if (tex < 0)
            tex = Offset(x => x.Name.ContainsAscii("tex") && x.Count == 3);
        if (position < 0 || tex < 0 || normal < 0)
            return e;
        var vertices = new List<float>();
        if (tangentAt < 0)
        {
            tangentAt = stride;
            for (var v = 0; v < count; v++)
            {
                vertices.AddRange(e.Vertices.AsSpan(v * stride, stride));
                vertices.AddRange([0f, 0f, 0f, 0f]);
            }
            stride += 4;
            streams = [.. streams, new WrbMeshEntry.Stream("tangent", 0, 4, 0, 0x2b)];
        }
        else
            vertices.AddRange(e.Vertices);
        Vector3 V3(int v, int at) => new(vertices[(v * stride) + at], vertices[(v * stride) + at + 1], vertices[(v * stride) + at + 2]);
        // 1812db920 takes this generator with gameinfo MeshCompiler/UseMikkTSpace (KeyValues GetInt, default 0); the
        // other path (181257170) is not ported.
        if (Compiling.GameInfo.Int("ResourceCompiler/MeshCompiler/UseMikkTSpace", 0) == 0)
            throw new NotSupportedException("gameinfo MeshCompiler/UseMikkTSpace 0 (CMesh_ComputeTangents' per-axis path) is not ported");
        var corners = MeshTangents.Corners([.. Enumerable.Range(0, count).Select(v => V3(v, position))], [.. Enumerable.Range(0, count).Select(v => V3(v, normal))],
                                           [.. Enumerable.Range(0, count).Select(v => new Vector2(vertices[(v * stride) + tex], vertices[(v * stride) + tex + 1]))], e.Indices);
        var indices = (int[])e.Indices.Clone();
        var seen = new List<bool>(new bool[count]);
        void Set(int v, Vector4 t) => (vertices[(v * stride) + tangentAt], vertices[(v * stride) + tangentAt + 1], vertices[(v * stride) + tangentAt + 2], vertices[(v * stride) + tangentAt + 3]) = (t.X, t.Y, t.Z, t.W);
        for (var c = 0; c < indices.Length; c++)
        {
            var (v, t) = (indices[c], corners[c]);
            if (!seen[v])
            {
                seen[v] = true;
                Set(v, t);
                continue;
            }
            var at = (v * stride) + tangentAt;
            if (MathF.Abs(vertices[at] - t.X) < 0.0001f && MathF.Abs(vertices[at + 1] - t.Y) < 0.0001f && MathF.Abs(vertices[at + 2] - t.Z) < 0.0001f && vertices[at + 3] == t.W)
                continue;
            var copy = vertices.Count / stride;
            vertices.AddRange(vertices.GetRange(v * stride, stride));
            seen.Add(true);
            Set(copy, t);
            indices[c] = copy;
        }
        return e with { Stride = stride, Vertices = [.. vertices], Indices = indices, Facts = e.Facts with { Streams = streams, Stride = stride } };
    }

    // The model compiler's mesh merge (180344ae0, from ModelCompile_WeldMeshes 18033f200): each mesh i
    // not yet taken (i up to the next to last) gathers the later untaken meshes j with its material
    // (V_stricmp), +0x184, tint (both unset, or both set and equal) and stream layout (name, semantic,
    // index, offset, count, +0x1c, +0x1d). A group of two or more is CMesh_Concatenate'd (1812dd570, Append below) in that order
    // into a new mesh appended to the list, and its members leave it; a mesh no group took keeps its
    // place. So the draws are the unmerged meshes in order, then the merged groups in first-use order
    // (atixref's blocklight shadow objects: a lone toolsblocklight or VertexPaintTintColor mesh first).
    private static List<List<WorldNodeEntry>> ByMaterial(IReadOnlyList<WorldNodeEntry> meshes)
    {
        var taken = new bool[meshes.Count];
        var merged = new List<List<WorldNodeEntry>>();
        for (var i = 0; i < meshes.Count - 1; i++)
        {
            if (taken[i] || meshes[i].Facts.NoCollapse)
                continue;
            var group = new List<WorldNodeEntry> { meshes[i] };
            for (var j = i + 1; j < meshes.Count; j++)
            {
                if (taken[j] || meshes[j].Facts.NoCollapse || !Merges(meshes[i], meshes[j]))
                    continue;
                group.Add(meshes[j]);
                taken[i] = taken[j] = true;
            }
            if (group.Count > 1)
                merged.Add(group);
        }
        return [.. Enumerable.Range(0, meshes.Count).Where(i => !taken[i]).Select(i => new List<WorldNodeEntry> { meshes[i] }), .. merged];
    }

    private static bool Merges(WorldNodeEntry a, WorldNodeEntry b)
    {
        if (Io.Tier0Strings.IgnoreCase.Compare(a.Material, b.Material) != 0 || a.Facts.Mesh184 != b.Facts.Mesh184)
            return false;
        var (ta, tb) = (MeshTint(a.Facts), MeshTint(b.Facts));
        if (ta.Set != tb.Set || (ta.Set && ta.Value != tb.Value))
            return false;
        return SameLayout(a.Facts.Streams, b.Facts.Streams);
    }

    // CMesh +0x14f and +0x154 as the model compile sees them (CMesh_SetTint, see DrawTint).
    private static (bool Set, Vector4 Value) MeshTint(WrbMeshEntry e)
        => e.DebugColor ? (true, e.DebugColorValue) : e.Field28 != Vector4.One ? (true, e.Field28) : (false, default);

    // The stream compare of 180344ae0: name (case-blind), index, count and +0x1d per stream in order
    // (the offsets follow from the counts; +8 and +0x1c are empty for map meshes, the type is not compared).
    private static bool SameLayout(IReadOnlyList<WrbMeshEntry.Stream> a, IReadOnlyList<WrbMeshEntry.Stream> b)
        => a.Count == b.Count && a.Zip(b).All(p => Io.Tier0Strings.IgnoreCase.Compare(p.First.Name, p.Second.Name) == 0
                                                   && p.First.Index == p.Second.Index && p.First.Count == p.Second.Count && p.First.Precise == p.Second.Precise);

    private static (float[] Vertices, int[] Indices) Append(List<WorldNodeEntry> group)
    {
        if (group.Count == 1)
            return (group[0].Vertices, group[0].Indices);
        var vertices = new List<float>();
        var indices = new List<int>();
        foreach (var e in group)
        {
            var at = vertices.Count / e.Stride;
            vertices.AddRange(e.Vertices);
            indices.AddRange(e.Indices.Select(i => i + at));
        }
        return ([.. vertices], [.. indices]);
    }

    private static List<Physics.MeshWeld.Stream> WeldStreams(IReadOnlyList<WrbMeshEntry.Stream> streams)
    {
        var list = new List<Physics.MeshWeld.Stream>();
        var at = 0;
        foreach (var s in streams)
        {
            list.Add(new Physics.MeshWeld.Stream(s.Name, at, s.Count, false, s.Type));
            at += s.Count;
        }
        return list;
    }

    private static Dictionary<string, int> StreamOffsets(IReadOnlyList<WrbMeshEntry.Stream> streams)
    {
        var offsets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var at = 0;
        foreach (var s in streams)
        {
            offsets[$"{s.Name}:{s.Index}"] = at;
            at += s.Count;
        }
        return offsets;
    }

    private static Vector3[] Positions(NodeDraw.Result g, int stride, int at)
    {
        var p = new Vector3[g.VertexCount];
        for (var v = 0; v < p.Length; v++)
            p[v] = new Vector3(g.Vertices[(v * stride) + at], g.Vertices[(v * stride) + at + 1], g.Vertices[(v * stride) + at + 2]);
        return p;
    }

    private static Vector2[]? TexcoordValues(NodeDraw.Result g, int stride, Dictionary<string, int> offsets)
    {
        if (!offsets.TryGetValue("texcoord:0", out var at))
            return null;
        var uv = new Vector2[g.VertexCount];
        for (var v = 0; v < uv.Length; v++)
            uv[v] = new Vector2(g.Vertices[(v * stride) + at], g.Vertices[(v * stride) + at + 1]);
        return uv;
    }

    // A layout field, its vertex buffer and the mesh stream it packs ("name:index").
    private sealed record Slot(WorldNodeModel.LayoutField Field, int Buffer, string Stream, int Count);

    // The per-vertex lighting stream is the semantic table's color 1, the lightmap's uvs its texcoord 3.
    private static (string Name, int Index) Key(WrbMeshEntry.Stream s)
        => s.Name.Equals("PerVertexLighting", StringComparison.OrdinalIgnoreCase) ? ("color", 1)
         : s.Name.Equals("LightmapUV", StringComparison.OrdinalIgnoreCase) ? ("texcoord", 3) : (s.Name, s.Index);

    private static bool Reads(IReadOnlyList<Source2ContainerAuthor.MaterialAuthoring.InputSignatureElement> elements, WrbMeshEntry.Stream s)
        => elements.Any(x => MaterialStreams.Inputs([x.Semantic]) is [var m] && Io.Tier0Strings.EqualsIgnoreCase(m.Name, Key(s).Name) && m.Index == Key(s).Index);

    // MapBuilder_CMeshToHalfEdge's row table (18243b690): name and float count, then by count alone
    // (18243b820); the half-edge field type and whether it is per vertex (+0x24 clear) or per face vertex.
    private static readonly (string Name, int Count, int Type, bool PerVertex)[] NamedRows =
    [
        ("position", 2, 9, true), ("position", 3, 12, true), ("normal", 3, 13, false), ("tangent", 3, 14, false),
        ("tangent", 4, 18, false), ("texcoord", 2, 10, false), ("color", 1, 2, false),
        ("vertexPaintTintColor", 1, 2, false), ("vertexPaintBlendParams", 1, 2, false),
    ];

    private static readonly int[] CountRowTypes = [3, 8, 11, 17];

    // The DMX writer's group per half-edge type (table 1822b73e0): 2 int, 3 float, 8 color, 9 Vector2,
    // 10 Vector3, 11 Vector4.
    private static int DmeGroup(int type) => type switch
    {
        1 => 2, 2 => 8, 3 => 3, 8 or 9 or 10 => 9, >= 11 and <= 16 => 10, _ => 11,
    };

    // HalfEdge_WriteDmeMesh (180d4f480) writes the vertex fields (+0x38), then the face-vertex fields (+0xb0),
    // each pass as 180d4cfe0 (type 12 only), 180d4cc00 (float), 180d4cdf0 (Vector2), 180d4cfe0 (other Vector3),
    // 180d4d1d0 (Vector4), 180d4ca10 (int), 180d4d3c0 (color); a group keeps its fields in the order
    // 1813319d0 added them, the mesh's (its per-type adders, called for each stream in this order: 181323b30,
    // 181324440, 181324da0, 1813256b0, 181325ff0, 181326920, 181327b30, 181327220; ledger 411). 180d463b0 lists the
    // DmeMesh's fields in that order and
    // DmeMeshToCMesh's stream layout (180d473d0) follows it.
    private static readonly int[] DmeGroupOrder = [3, 9, 10, 11, 2, 8];

    private static int? DmeFieldKey(WrbMeshEntry.Stream s, int at)
    {
        var row = NamedRows.FirstOrDefault(r => r.Count == s.Count && Io.Tier0Strings.EqualsIgnoreCase(s.Name, r.Name));
        var (type, perVertex) = row.Name != null ? (row.Type, row.PerVertex)
            : s.Count is >= 1 and <= 4 ? (CountRowTypes[s.Count - 1], false)
            // Any other count takes the "invalid" row (18243b958, type 0, class 0): no writer adds it.
            : (0, false);
        if (type == 0)
            return null;
        var pass = type == 12 ? 0 : 1 + Array.IndexOf(DmeGroupOrder, DmeGroup(type));
        return (perVertex ? 0 : 1 << 20) + (pass << 16) + at;
    }

    // The DmeMesh's field order after the model compile's round trip: CMesh -> half-edge (1813319d0) ->
    // DmeMesh (180d4f480) -> CMesh (DmeMeshToCMesh). The first blendweight(s) and blendindices stream
    // (lowest index, 1812e0b10) skip the rows; 180d4f1f0 writes them after both passes, weights first
    // (181899f00). A stream no writer takes is not in the DmeMesh.
    private static IEnumerable<WrbMeshEntry.Stream> DmeFieldOrder(IReadOnlyList<WrbMeshEntry.Stream> streams)
    {
        int Lowest(params string[] names) => streams.Select((s, i) => (s, i))
            .Where(x => names.Any(n => Io.Tier0Strings.EqualsIgnoreCase(x.s.Name, n)))
            .OrderBy(x => x.s.Index).ThenBy(x => x.i).Select(x => x.i).DefaultIfEmpty(-1).First();
        var weights = Lowest("blendweight", "blendweights");
        var indices = Lowest("blendindices");
        var keyed = new List<(int Key, WrbMeshEntry.Stream Stream)>();
        for (var i = 0; i < streams.Count; i++)
        {
            int? key = i == weights ? 1 << 22 : i == indices ? (1 << 22) + 1 : DmeFieldKey(streams[i], i);
            if (key is { } k)
                keyed.Add((k, streams[i]));
        }
        return keyed.OrderBy(x => x.Key).Select(x => x.Stream);
    }

    private static List<Slot> Layout(List<DrawInput> draws, MaterialFacts facts, bool aggregate, bool mapMesh, Func<int, uint>? texcoordFormat = null)
    {
        var signature = facts.Signature;
        // FUN_1802f5680 builds the depth and remainder layouts when the material has a depth
        // list; AddDrawDescriptors (1802ed7f0) splits when both have fields, so a depth list
        // that reads every stream keeps one buffer.
        var splits = facts.Depth.Count > 0
                     && draws[0].Streams.Any(x => !x.Name.Equals("tangent", StringComparison.OrdinalIgnoreCase) && !Reads(facts.Depth, x));
        var slots = new List<Slot>();
        var offsets = new int[2];
        foreach (var s in DmeFieldOrder(draws[0].Streams))
        {
            if (s.Name.Equals("tangent", StringComparison.OrdinalIgnoreCase))
                continue;
            var input = signature.FirstOrDefault(x => MaterialStreams.Inputs([x.Semantic]) is [var m] && Io.Tier0Strings.EqualsIgnoreCase(m.Name, s.Name) && m.Index == s.Index);
            // CMesh_BuildPackedInputLayout (181364720, flags 0 from ModelCompile_MeshInputLayouts' global
            // 18307e21e): with a signature, a field none of its elements takes is dropped unless
            // InputLayout_MatchSignature's second pass keeps it (181363de0: PerVertexLighting, LightmapUV,
            // PropWorldOrigin, curvature, bentnormal, blendindices, blendweight(s)); with none (param_7
            // null) every field stays, with no semantic (atixref's milwall001).
            if (input == null && signature.Count > 0 && !KeptUnmatched.Contains(s.Name))
                continue;
            uint format = s.Name.ToLowerInvariant() switch
            {
                "position" => R32G32B32Float,
                "texcoord" => texcoordFormat?.Invoke(s.Index) ?? TexcoordFormat(draws, s, aggregate),
                "normal" or "vertexgenericintegerdata" => R32Uint,
                "pervertexlighting" => R16G16B16A16Float,
                "lightmapuv" => R16G16Unorm,
                _ => TableFormat(s.Name, s.Index, s.Count) is var f and not 0 ? f : R8G8B8A8Unorm,
            };
            // WRB_CompressTexcoordsToSnorm (1802f6840) tests a 2-float texcoord with 1802fc990 and a 4-float one with
            // 1802fcb30 (all four components), and only when the stream's table format has two components; a texcoord
            // set past 1 takes the table's own format (181364720: set 2 R32_FLOAT, 3 R16G16_UNORM, 4 R16G16B16A16_FLOAT).
            // TexcoordFormat covers sets 0 and 1 of two floats; anything else is refused (ledger 411).
            if (s.Name.Equals("texcoord", StringComparison.OrdinalIgnoreCase) && texcoordFormat == null && (s.Count != 2 || s.Index > 1))
                throw new NotSupportedException($"a node model texcoord stream of set {s.Index} with {s.Count} floats (its table format and 1802fcb30) is not ported");
            var buffer = splits && !Reads(facts.Depth, s) ? 1 : 0;
            var offset = offsets[buffer];
            var field = input != null
                ? new WorldNodeModel.LayoutField(input.D3DSemanticName, input.D3DSemanticIndex, format, offset, Truncate(input.Semantic))
                // CMesh_BuildPackedInputLayout (181364720) names every field after its CMesh stream (V_strncpy of the
                // name, the index from the stream's +0x10). With a signature, InputLayout_MatchSignature's second pass
                // (181363de0, 1813641c0..181364330) renames a field it keeps (PerVertexLighting, LightmapUV, ...)
                // through the semantic table 183014ae0 (LightmapUV is texcoord 3, PerVertexLighting color 1), with no
                // shader semantic. With none (a material that has no input signature) it never runs, so every field
                // keeps its stream's name: MEASURED on s2c_prefabprobe4's lit build, the six draws Valve marks
                // m_bIsNotMatchedToMaterial (vism0_mt_* and nv_mesh_base: sorrento_hd/muesli_logo, decals/helipad...)
                // carry LIGHTMAPUV0, and all 445 lightmap fields of draws with a signature TEXCOORD3.
                : signature.Count > 0 ? new WorldNodeModel.LayoutField(Key(s).Name, Key(s).Index, format, offset, "")
                : new WorldNodeModel.LayoutField(s.Name, s.Index, format, offset, "");
            slots.Add(new Slot(field, buffer, $"{s.Name}:{s.Index}", s.Count));
            offsets[buffer] += FormatSize(format);
        }
        return slots;
    }

    /// <summary>
    /// ModelCompile_MeshInputLayouts' fourth layout (1802f5680, read with its disassembly for the names), made for a
    /// mesh whose material has a signature when the compile is not embedded_map_mesh (18307e218, the compile's
    /// "embedded_map_mesh" bool, 1802fa006): the mesh's streams in their order that the main layout did not take,
    /// those named position, texcoord, color, normal, tangent, blendweight, blendweights or blendindices or starting
    /// with VertexPaint (V_StringAfterPrefix), laid out by 181365760 with the main layout's formats. Mako's
    /// func_breakable crates keep texcoord 1, VertexPaintTintColor and VertexPaintBlendParams there.
    /// The tangent rides in the normal field, so the main layout's normal takes it.
    /// </summary>
    private static List<Slot> ToolsLayout(DrawInput d, List<Slot> main)
    {
        var used = main.Select(l => l.Stream).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tools = new List<Slot>();
        var offset = 0;
        foreach (var s in d.Streams)
        {
            var key = $"{s.Name}:{s.Index}";
            if (used.Contains(key) || (s.Name.Equals("tangent", StringComparison.OrdinalIgnoreCase) && used.Contains("normal:0")))
                continue;
            if (!ToolsStream(s.Name))
                continue;
            uint format = s.Name.ToLowerInvariant() switch
            {
                "position" => R32G32B32Float,
                "texcoord" => R32G32Float,
                "normal" => R32Uint,
                _ => TableFormat(s.Name, s.Index, s.Count) is var f and not 0 ? f : R8G8B8A8Unorm,
            };
            var (stream, index) = Key(s);
            tools.Add(new Slot(new WorldNodeModel.LayoutField(stream, index, format, offset, ""), 0, key, s.Count));
            offset += FormatSize(format);
        }
        return tools;
    }

    // V_ZSTD_compress (the simple API, ZSTD_compress) at V_ZSTD_maxCLevel.
    private static unsafe byte[]? ZstdCompress(byte[] source)
    {
        var bound = (int)ZstdSharp.Unsafe.Methods.ZSTD_compressBound((nuint)source.Length);
        var output = new byte[bound];
        fixed (byte* src = source)
        fixed (byte* dst = output)
        {
            var written = ZstdSharp.Unsafe.Methods.ZSTD_compress(dst, (nuint)bound, src, (nuint)source.Length, ZstdSharp.Unsafe.Methods.ZSTD_maxCLevel());
            if (ZstdSharp.Unsafe.Methods.ZSTD_isError(written))
                return null;
            return output.AsSpan(0, (int)written).ToArray();
        }
    }

    /// <summary>A stream name the tools layout takes when the main layout leaves it.</summary>
    public static bool ToolsStream(string name) => ToolsNames.Contains(name) || name.StartsWith("VertexPaint", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ToolsNames = new(
        ["position", "texcoord", "color", "normal", "tangent", "blendweight", "blendweights", "blendindices"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KeptUnmatched = new(
        ["PerVertexLighting", "LightmapUV", "PropWorldOrigin", "curvature", "bentnormal", "blendindices", "blendweights", "blendweight"], StringComparer.OrdinalIgnoreCase);

    // The shader semantic is kept in a 32-byte buffer.
    private static string Truncate(string s) => s.Length > 31 ? s[..31] : s;

    // A layout as the set match sees it: an R16G16_SNORM texcoord is the R16G16_FLOAT it was compressed from.
    private static IEnumerable<(WorldNodeModel.LayoutField, int)> Uncompressed(List<Slot> slots)
        => slots.Select(l => (l.Field.Format == R16G16Snorm ? l.Field with { Format = R16G16Float } : l.Field, l.Buffer));

    private static uint TexcoordFormat(List<DrawInput> draws, WrbMeshEntry.Stream s, bool aggregate)
    {
        var maxima = new List<(bool Precise, float Max)>();
        foreach (var d in draws)
        {
            var offsets = StreamOffsets(d.Streams);
            var at = offsets[$"{s.Name}:{s.Index}"];
            var precise = d.Streams.First(x => x.Name == s.Name && x.Index == s.Index).Precise != 0;
            var m = 0f;
            for (var v = 0; v < d.Geometry.VertexCount; v++)
                for (var k = 0; k < 2; k++)
                    m = MathF.Max(m, MathF.Abs(d.Geometry.Vertices[(v * d.Stride) + at + k]));
            maxima.Add((precise, m));
        }
        var promoted = aggregate && NodeDraw.RunPrecise(maxima);
        return NodeDraw.TexcoordFormat(promoted || maxima.Any(x => x.Precise), maxima.Where(x => !x.Precise).Select(x => x.Max)) switch
        {
            "R32G32_FLOAT" => R32G32Float,
            "R16G16_SNORM" => R16G16Snorm,
            _ => R16G16Float,
        };
    }

    /// <summary>A packed extra vertex stream buffer: its layout fields, bytes per vertex and data.</summary>
    public sealed record ExtraStream(IReadOnlyList<WorldNodeModel.LayoutField> Fields, int Stride, int VertexCount, byte[] Data);

    /// <summary>
    /// A painted prop_static's extra vertex stream buffer (ledger 406), as CWorldRendererBuilderNode::CompileNode builds
    /// it ("Building vertex override streams", rc 0923 at 180277ab0 + its line 1680..): the record's float4 CMesh
    /// (1802b7ba0: one 4-float stream per painted stream, in the record's order, stream index 0) laid out against its
    /// draw's material by Material_InputLayout (1812e03a0) and CMesh_BuildInputLayout (181365710, a call of
    /// CMesh_BuildPackedInputLayout 181364720): the streams in the CMesh's order (no DmeMesh round trip here), a
    /// stream the signature does not read dropped, the format from the stream table, then packed as a draw's vertices
    /// (181365ce0, <see cref="Pack"/>). A name whose format comes from anything but the stream table (texcoord,
    /// position, normal, ...) or carries an index suffix is refused: not measured.
    /// </summary>
    public static ExtraStream ExtraVertexStream(IReadOnlyList<(string Name, float[] Values)> streams, int vertexCount, MaterialFacts facts)
    {
        var stride = streams.Count * 4;
        var vertices = new float[vertexCount * stride];
        var offsets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < streams.Count; i++)
        {
            var (name, values) = streams[i];
            if (name.Contains('$') || name.ToLowerInvariant() is "texcoord" or "position" or "normal" or "tangent" or "pervertexlighting" or "lightmapuv"
                    or "vertexgenericintegerdata" or "blendindices" or "blendweight" or "blendweights")
                throw new NotSupportedException($"an extra vertex stream named {name} (its packed format is not measured)");
            offsets[$"{name}:0"] = i * 4;
            for (var v = 0; v < vertexCount; v++)
                Array.Copy(values, v * 4, vertices, (v * stride) + (i * 4), 4);
        }
        var signature = facts.Signature;
        var slots = new List<Slot>();
        var offset = 0;
        foreach (var (name, _) in streams)
        {
            var input = signature.FirstOrDefault(x => MaterialStreams.Inputs([x.Semantic]) is [var m] && Io.Tier0Strings.EqualsIgnoreCase(m.Name, name) && m.Index == 0);
            if (input == null && signature.Count > 0 && !KeptUnmatched.Contains(name))
                continue;
            var format = TableFormat(name, 0, 4) is var f and not 0 ? f : R8G8B8A8Unorm;
            var field = input != null
                ? new WorldNodeModel.LayoutField(input.D3DSemanticName, input.D3DSemanticIndex, format, offset, Truncate(input.Semantic))
                : new WorldNodeModel.LayoutField(name, 0, format, offset, "");
            slots.Add(new Slot(field, 0, $"{name}:0", 4));
            offset += FormatSize(format);
        }
        var data = new byte[vertexCount * offset];
        for (var v = 0; v < vertexCount; v++)
            Pack(data.AsSpan(v * offset, offset), vertices.AsSpan(v * stride, stride), offsets, slots);
        return new ExtraStream([.. slots.Select(s => s.Field)], offset, vertexCount, data);
    }

    private static int FormatSize(uint format) => format switch
    {
        R32G32B32A32Float => 16,
        R32G32B32Float => 12,
        R16G16B16A16Float => 8,
        R32G32Float => 8,
        _ => 4,
    };

    private static void Pack(Span<byte> to, ReadOnlySpan<float> v, Dictionary<string, int> offsets, IEnumerable<Slot> layout, bool renormalise = false)
    {
        foreach (var slot in layout)
        {
            var at = offsets[slot.Stream];
            var o = to[slot.Field.Offset..];
            // 181365ce0's general path: the field is zeroed and min(stream, format) components written; only a
            // stream named "color" pads to (0, 0, 0, 1) first. blendindices / blendweight(s) branch off at its first
            // name checks to a skinning path, not read: they keep the (0, 0, 0, 1) pad we had (Mako's pipes).
            var name = slot.Stream[..slot.Stream.IndexOf(':')];
            var color = name.Equals("color", StringComparison.OrdinalIgnoreCase) || name.Equals("blendindices", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("blendweight", StringComparison.OrdinalIgnoreCase) || name.Equals("blendweights", StringComparison.OrdinalIgnoreCase);
            var count = slot.Count;
            switch (slot.Field.Format)
            {
                case R32G32B32A32Float:
                    for (var k = 0; k < 4; k++)
                        BitConverter.TryWriteBytes(o[(k * 4)..], Pad(v, at, count, color, k));
                    break;
                case R32Float:
                    BitConverter.TryWriteBytes(o, v[at]);
                    break;
                case R32G32B32Float:
                    for (var k = 0; k < 3; k++)
                        BitConverter.TryWriteBytes(o[(k * 4)..], Pad(v, at, count, color, k));
                    break;
                case R32G32Float:
                    for (var k = 0; k < 2; k++)
                        BitConverter.TryWriteBytes(o[(k * 4)..], v[at + k]);
                    break;
                case R16G16Float:
                    for (var k = 0; k < 2; k++)
                        BitConverter.TryWriteBytes(o[(k * 2)..], ToHalf(v[at + k]));
                    break;
                case R16G16Snorm:
                    for (var k = 0; k < 2; k++)
                        BitConverter.TryWriteBytes(o[(k * 2)..], Snorm16(v[at + k]));
                    break;
                case R16G16Unorm:
                    for (var k = 0; k < 2; k++)
                        BitConverter.TryWriteBytes(o[(k * 2)..], Unorm16(v[at + k]));
                    break;
                case R16G16B16A16Float:
                    for (var k = 0; k < 4; k++)
                        BitConverter.TryWriteBytes(o[(k * 2)..], ToHalf(Pad(v, at, count, color, k)));
                    break;
                case R32Uint when slot.Stream.StartsWith("normal:", StringComparison.OrdinalIgnoreCase):
                    var n = new Vector3(v[at], v[at + 1], v[at + 2]);
                    var t = offsets.TryGetValue("tangent:0", out var ta) ? new Vector4(v[ta], v[ta + 1], v[ta + 2], v[ta + 3]) : Vector4.Zero;
                    if (renormalise)
                    {
                        n = MeshVectors.NormaliseYzx(n);
                        var tn = MeshVectors.NormaliseYzx(new Vector3(t.X, t.Y, t.Z));
                        t = new Vector4(tn, t.W);
                    }
                    var word = TangentFrame.Compress(n, t);
                    ObserveTangentFrame?.Invoke(n, t, word);
                    BitConverter.TryWriteBytes(o, word);
                    break;
                case R32Uint:
                    BitConverter.TryWriteBytes(o, BitConverter.SingleToUInt32Bits(v[at]));
                    break;
                default:
                    for (var k = 0; k < 4; k++)
                        o[k] = Unorm8(Pad(v, at, count, color, k));
                    break;
            }
        }
    }

    // A stream's component k, or the pad past its count: 1 for w of a "color" stream, else 0 (181365ce0).
    private static float Pad(ReadOnlySpan<float> v, int at, int count, bool color, int k)
        => k < count ? v[at + k] : color && k == 3 ? 1f : 0f;

    // As ConvertFloatToChannel: clamped, scaled and truncated (the lightmap's texcoord 3).
    private static ushort Unorm16(float v)
    {
        v = v < 0f ? 0f : v > 1f ? 1f : v;
        return (ushort)(v * 65535f);
    }

    public static short Snorm16(float v)
    {
        v = v < -1f ? -1f : v > 1f ? 1f : v;
        // CMesh_PackField truncates toward zero (atixref entity models: 6863, not 6864).
        return (short)(v * 32767f);
    }

    // ConvertFloatToChannel (181363b90): clamped, scaled and truncated.
    public static byte Unorm8(float v)
    {
        v = 0f <= v ? (v <= 1f ? v : 1f) : 0f;
        return (byte)(int)(v * 255f);
    }

    /// <summary>
    /// FUN_1802ea750, the packer's float to half: clamped to +-65504, the
    /// mantissa truncated, too small values flushed to signed zero below
    /// 2^-24, an infinity or NaN's sign kept with a zero or the largest value.
    /// </summary>
    public static ushort ToHalf(float value)
    {
        var bits = BitConverter.SingleToUInt32Bits(value);
        var sign = (ushort)((bits >> 16) & 0x8000);
        var low = (ushort)bits;
        if ((byte)(bits >> 23) == 0)
            return sign;
        if (((bits >> 23) & 0xff) == 0xff)
            return (bits & 0x7fffff) == 0 ? (ushort)(sign | (low & 0x7bff) | 0x7bff) : sign;
        var f = value > 65504f ? 65504f : value < -65504f ? -65504f : value;
        var fb = BitConverter.SingleToUInt32Bits(f);
        var biased = (int)((fb >> 23) & 0xff);
        var e = biased - 0x7f;
        var h = sign;
        if (-0x19 < e)
            h = (ushort)(sign | (low & 0x7fff));
        if (e < -14)
        {
            var shift = -biased;
            h = (ushort)(h & 0x83ff);
            if ((uint)(shift + 0x70) < 10)
            {
                var m = (fb & 0x7fffff) >> ((shift + 0x7e) & 0x1f);
                return (ushort)((((ushort)m + (1 << ((10 - (shift + 0x71)) & 0x1f))) ^ h) & 0x3ff ^ h);
            }
            return h;
        }
        if (e > 15)
            return (ushort)((h & 0xfbff) | 0x7bff);
        return (ushort)(((fb >> 13) & 0x3ff) | ((uint)((e + 15) * 0x400) & 0x7c00) | (uint)(h & 0x8000));
    }
}

namespace Source2.Compiler.Compiling;

/// <summary>
/// The gameinfo values resourcecompiler reads while it compiles: <c>KeyValues::GetInt / GetFloat / GetString</c> on the
/// root that vf 0x90 of the game info interface (183b5b360) returns, and the <c>GetGameInfoInt / Float / Bool / String</c>
/// wrappers whose callers keep the value in a static on first read. A compile that knows the install <see cref="Load"/>s
/// its <c>csgo/gameinfo.gi</c>; without one the values come from <see cref="Cs2Snapshot"/>, CS2's own file as of the
/// build named there. A path the text lacks gives the default each caller passes, read from its decompile.
/// </summary>
public static class GameInfo
{
    private static string? _text;
    private static string? _loadedFrom;
    private static Dictionary<string, object>? _root;

    /// <summary>CS2's csgo/gameinfo.gi as of 1.42.0.1: the ResourceCompiler MeshCompiler / TextureCompiler blocks and the
    /// SceneSystem / RenderSystem keys the resource compilers read (ComputeShaderSkinning, VulkanRequireDescriptorIndexing) (2026-11-24); used only when no install's
    /// file is loaded (the standalone CLI, a service without the game). Refresh it with the patch check.</summary>
    public const string Cs2Snapshot = """
        "GameInfo"
        {
            ResourceCompiler
            {
                DeprecatedBehaviorVersionsAllowed 1
                MeshCompiler
                {
                    PerDrawCullingData 1
                    EncodeVertexBuffer 1
                    EncodeVertexBufferVersion 1
                    EncodeVertexBufferLevel 3
                    EncodeIndexBuffer 1
                    UseMikkTSpace 1
                    MeshletConeWeight .15
                    SplitDepthStream 1
                }
                TextureCompiler
                {
                    Compression "lz4"
                    CompressMipsOnDisk "1"
                    CompressMinRatio "95"
                    AllowNP2Textures "1"
                    AllowPanoramaMipGeneration "1"
                    PublicToolsDefaultMaxRes "2048"
                }
            }
            SceneSystem
            {
                "ComputeShaderSkinning" "1"
            }
            RenderSystem
            {
                "VulkanRequireDescriptorIndexing" "1"
            }
        }
        """;

    /// <summary>The file in use: the install's after <see cref="Load"/>, else <see cref="Cs2Snapshot"/>.</summary>
    public static string Text => _text ?? Cs2Snapshot;

    /// <summary>Whether an install's gameinfo is loaded (not the snapshot).</summary>
    public static bool Loaded => _text is not null;

    /// <summary>Loads <c>csgo/gameinfo.gi</c> under <paramref name="game"/> (the install's <c>game</c> folder).</summary>
    public static void Load(string game)
    {
        var path = Path.GetFullPath(Path.Combine(game, "csgo", "gameinfo.gi"));
        if (_loadedFrom == path)
            return;
        Set(File.ReadAllText(path));
        _loadedFrom = path;
    }

    /// <summary>Uses <paramref name="text"/> as the gameinfo.</summary>
    public static void Set(string text)
    {
        _text = text;
        _root = null;
        _loadedFrom = null;
    }

    /// <summary>The children of a block by path (strings for values, dictionaries for blocks, names ignoring case, in
    /// file order); null when the path is missing. An empty path is the GameInfo root.</summary>
    public static Dictionary<string, object>? Node(string path)
    {
        var node = _root ??= Parse(Text);
        foreach (var part in path.Length == 0 ? [] : path.Split('/'))
        {
            if (!node.TryGetValue(part, out var next) || next is not Dictionary<string, object> d)
                return null;
            node = d;
        }
        return node;
    }

    /// <summary>The string at a path, or null.</summary>
    public static string? Value(string path)
    {
        int slash = path.LastIndexOf('/');
        return Node(slash < 0 ? "" : path[..slash]) is { } block && block.TryGetValue(path[(slash + 1)..], out var v) && v is string s ? s : null;
    }

    /// <summary><c>GetInt(path, fallback)</c>. A path that names a block is refused: its value is its first child's
    /// pointer (see <see cref="IsSet"/>).</summary>
    public static int Int(string path, int fallback) => Value(path) is { } v ? Atoi(v) : NotBlock(path, fallback);

    /// <summary><c>GetFloat(path, fallback)</c>; a block is refused (its type-0 read is not ported).</summary>
    public static float Float(string path, float fallback) => Value(path) is { } v ? Atof(v) : NotBlock(path, fallback);

    /// <summary><c>GetGameInfoBool(path, fallback)</c>: the int value is not 0; a block is refused.</summary>
    public static bool Bool(string path, bool fallback) => Value(path) is { } v ? Atoi(v) != 0 : NotBlock(path, fallback);

    /// <summary><c>GetGameInfoString(path, fallback)</c>; a block is refused.</summary>
    public static string String(string path, string fallback) => Value(path) ?? NotBlock(path, fallback);

    /// <summary>
    /// <c>KeyValues::GetInt(path, fallback) != 0</c> as the callers that only test it read it (BakeLightMap's channel
    /// list 180246ea0, the entities-only check 1800fd550). tier0's GetInt (1800b20c0) finds the key and reads it by type
    /// (1800b1f10: types 0, 2, 4 and 6 return the dword at +0, 7 returns 0); a block is type 0 with its first child's
    /// pointer at +0 (FindKey 1800b0db0 walks the children from there when bit 0x40000000 is set), so a block with a child
    /// reads as the pointer's low dword, never 0 for a heap node below a 4 GiB boundary. CS2's directional_irradiance and
    /// debug_chart_color channels are such blocks. An empty block is refused (whether it stores 0 there is unread).
    /// </summary>
    public static bool IsSet(string path, bool fallback)
    {
        if (Value(path) is { } v)
            return Atoi(v) != 0;
        if (Node(path) is not { } block)
            return fallback;
        if (block.Count == 0)
            throw new NotSupportedException($"gameinfo {path}: an empty block's KeyValues GetInt is not read");
        return true;
    }

    private static T NotBlock<T>(string path, T fallback) => Node(path) is null
        ? fallback
        : throw new NotSupportedException($"gameinfo {path} is a block: KeyValues reads its first child's pointer there (1800b1f10), which is not modelled");

    // KeyValues text: quoted or bare tokens, braces, // comments; a [condition] after a value is skipped. The first
    // block is the GameInfo root.
    private static Dictionary<string, object> Parse(string text)
    {
        var tokens = new List<string?>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
                i++;
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                while (i < text.Length && text[i] != '\n')
                    i++;
            else if (c is '{' or '}')
            {
                tokens.Add(c == '{' ? null : "}");
                i++;
            }
            else if (c == '[')
                while (i < text.Length && text[i++] != ']') { }
            else if (c == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0)
                    end = text.Length;
                tokens.Add(text[(i + 1)..end]);
                i = end + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not '{' and not '}' and not '"')
                    i++;
                tokens.Add(text[start..i]);
            }
        }
        var at = 0;
        Dictionary<string, object> Block()
        {
            var keys = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (at < tokens.Count && tokens[at] != "}")
            {
                var name = tokens[at++] ?? "";
                if (at < tokens.Count && tokens[at] == null)
                {
                    at++;
                    var inner = Block();
                    at++;
                    keys.TryAdd(name, inner);
                }
                else if (at < tokens.Count)
                    keys.TryAdd(name, tokens[at++] ?? "");
            }
            return keys;
        }
        var top = Block();
        return top.Values.FirstOrDefault() as Dictionary<string, object> ?? [];
    }

    // V_atoi / V_atofloat32 as KeyValues reads a string value: blanks, a sign, then the longest number prefix.
    private static int Atoi(string s)
    {
        int i = 0, sign = 1;
        long v = 0;
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
        if (i < s.Length && (s[i] == '+' || s[i] == '-')) { sign = s[i] == '-' ? -1 : 1; i++; }
        while (i < s.Length && char.IsAsciiDigit(s[i]) && v < int.MaxValue) v = v * 10 + (s[i++] - '0');
        return (int)Math.Clamp(sign * v, int.MinValue, int.MaxValue);
    }

    private static float Atof(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?");
        return m.Success ? float.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) : 0f;
    }
}

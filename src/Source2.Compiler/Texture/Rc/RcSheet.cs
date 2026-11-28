using System.Buffers.Binary;
using System.Globalization;

namespace Source2.Compiler.RcTexture;

/// <summary>
/// A <c>.mks</c> input of a texture compile as resourcecompiler builds it (rc 0923): the script parsed
/// (TextureSheet_ParseMks 181e9f5e0), the frame images packed into one atlas (Texture_GenerateSheetData
/// 1801335f0: the best-packing search 181e8f210, the pack 181e906d0, the flat packer 181e908d0 and its
/// placer 181e8f880, the copy 181e8f620) and the SHEET block written (TextureSheet_WriteSheet 181e91330).
/// The atlas then goes through the ordinary texture compile as the input image (CTextureObject::ReadFromFile
/// 18013a2e0). Only the default path is ported: <c>packmode rgba</c> / <c>flat</c>, plain sequences,
/// <c>loop</c> / <c>clamp</c>, one image a frame, and images whose edges are not fully transparent (no crop
/// margin and no overlap: 181e988c0 and 181e98630 find none); everything else is refused (map ledger 418).
/// </summary>
internal static class RcSheet
{
    /// <summary>The atlas as the frame gets it (RGBA floats, row-major: each frame pixel as FloatBitMap's linear load gives
    /// it, v * (1/255f) for a width that is a multiple of 4, else v / 255f; 0 elsewhere: 181e908d0 clears the float atlas
    /// of channel mask 0xf), its size, the SHEET payload and the frame images read, in load order.</summary>
    public sealed record Result(float[] Rgba, int Width, int Height, byte[] Sheet, IReadOnlyList<string> Images);

    private sealed record Frame(string Image, float Time);

    private sealed class Sequence
    {
        public int Number;
        public bool Loop;
        public readonly List<Frame> Frames = [];
    }

    // 181e906d0: the pad is 4 << the sheet's +0x2c, or 1 once alpha crop is forced (+0x58). +0x2c is the document's +4
    // (181e900b0), which the parser sets to 2 before the first line (181e9f5e0) and nothing in the grammar changes: 16.
    private const int Pad = 4 << 2;
    // 181e908d0 / 181e8f210: the trial and maximum height are the sheet's +0x5c (181e91320: at least 1) << 12.
    private const int MaxSize = 1 << 12;

    /// <summary>Builds the sheet from the script's text; <paramref name="image"/> reads a frame image by the
    /// name the script gives (relative to the script).</summary>
    public static Result Build(string text, string scriptPath, Func<string, byte[]?> image)
    {
        var sequences = Parse(text, scriptPath);
        // CAmalgamatedTexture_LoadImages: each image once, in the order the frames first name it.
        var names = new List<string>();
        foreach (var s in sequences)
            foreach (var f in s.Frames)
                if (!names.Contains(f.Image, StringComparer.Ordinal))
                {
                    if (names.Any(n => string.Equals(n, f.Image, StringComparison.OrdinalIgnoreCase)))
                        throw new NotSupportedException($"{scriptPath}: frame images differing only in case ({f.Image}) are not measured");
                    names.Add(f.Image);
                }
        var images = new List<(byte[] Rgba, int W, int H)>();
        foreach (var name in names)
        {
            var bytes = image(name) ?? throw new InvalidOperationException($"{scriptPath}: missing image file \"{name}\" (\"ERROR: Sheetcompiler - Missing image file\")");
            if (!HasAlphaChannel(bytes, name))
                throw new NotSupportedException($"{scriptPath}: {name} has no alpha channel; the atlas copy (181e8f620) skips absent channels, which is not ported");
            var (rgba, w, h) = VtexCompiler.DecodeRgba(bytes, name);
            if (TransparentEdge(rgba, w, h))
                throw new NotSupportedException($"{scriptPath}: {name} has a fully transparent edge row or column; crop margins (181e988c0) and overlaps (181e98630) are not ported");
            images.Add((rgba, w, h));
        }
        var padded = images.Select(i => (W: RoundUp(i.W), H: RoundUp(i.H))).ToList();

        var width = BestWidth(padded, scriptPath);
        var (atlasW, atlasH, positions) = Pack(padded, width) ?? throw new InvalidOperationException($"{scriptPath}: failed to pack images");
        var atlas = new float[atlasW * atlasH * 4];
        for (var i = 0; i < images.Count; i++)
        {
            var (rgba, w, h) = images[i];
            var (px, py) = positions[i];
            // 181e8f620: rows and columns past the image repeat its last row and column up to the padded size.
            for (var r = 0; r < padded[i].H; r++)
            {
                var sy = Math.Min(r, h - 1);
                for (var c = 0; c < padded[i].W; c++)
                {
                    var sx = Math.Min(c, w - 1);
                    var src = ((sy * w) + sx) * 4;
                    var dst = (((py + r) * atlasW) + px + c) * 4;
                    for (var k = 0; k < 4; k++)
                    {
                        var v = rgba[src + k];
                        var f = w >= 4 && w % 4 == 0 ? v * (1f / 255f) : v / 255f;
                        atlas[dst + k] = f;
                    }
                }
            }
        }
        var sheet = WriteSheet(sequences, names, images, positions, atlasW, atlasH, scriptPath);
        return new Result(atlas, atlasW, atlasH, sheet, names);
    }

    /// <summary>
    /// How many mip levels a sheet stores: CompileResourceInternal (180133da0) raises the minimum mip size to
    /// 181e8f590's max(4, min(width, height) >> +0x2c) (+0x2c = 2); no stored level has a smaller side under it
    /// (sheet_probe_1127: 64x16 keeps 3; sheet_probe2_1127: 128x64 keeps 3, to 32x16). The reflectivity still
    /// comes from the whole chain (sheet_probe3_1127).
    /// </summary>
    public static int LevelCap(int width, int height)
    {
        var side = Math.Min(width, height);
        var minimum = Math.Max(4, side >> 2);
        var levels = 0;
        for (var s = side; s >= minimum; s >>= 1)
            levels++;
        return Math.Max(1, levels);
    }

    /// <summary>The frame images a script names, each once in load order (CAmalgamatedTexture_LoadImages).</summary>
    public static IReadOnlyList<string> FrameImages(string text, string scriptPath)
    {
        var names = new List<string>();
        foreach (var s in Parse(text, scriptPath))
            foreach (var f in s.Frames)
                if (!names.Contains(f.Image, StringComparer.Ordinal))
                    names.Add(f.Image);
        return names;
    }

    // 181e988c0 with no crop: the image's size rounded up to the pad.
    private static int RoundUp(int size) => (size - 1 + Pad) - ((size - 1 + Pad) % Pad);

    // 181e8f210: from MaxSize down to 64, the dry pack of least area (ties: the smaller h / w + w / h, integer
    // division, 1 when square), the width shrunk to the smallest halving that still holds it.
    private static int BestWidth(List<(int W, int H)> images, string scriptPath)
    {
        int bestArea = 0x40000000, bestAspect = 0x40000000, best = -1;
        var trial = MaxSize;
        while (trial > 0x3f)
        {
            if (Pack(images, trial) is not { } packed)
                break;
            var (w, h) = (packed.Width, packed.Height);
            var area = w * h;
            var aspect = w == h ? 1 : (h / w) + (w / h);
            var next = trial;
            var improved = false;
            if (area < bestArea)
            {
                for (var half = trial >> 1; w <= half; half >>= 1)
                    next = half;
                improved = true;
            }
            else if (area == bestArea && aspect < bestAspect)
                improved = true;
            trial = next >> 1;
            if (improved)
                (best, bestArea, bestAspect) = (next, area, aspect);
        }
        if (best < 0)
            throw new InvalidOperationException($"{scriptPath}: packing error: failed to pack images");
        return best;
    }

    // 181e908d0 / 181e8f880 with no overlap: a shelf packer. An image goes at the row's end when it fits the
    // width and MaxSize high, else a new row starts at the tallest extent so far; a row with nothing in it that
    // still does not fit fails. The used extents are rounded up to powers of two.
    private static (int Width, int Height, List<(int X, int Y)> Positions)? Pack(List<(int W, int H)> images, int width)
    {
        int x = 0, y = 0, maxY = 0, maxX = 0;
        var positions = new List<(int, int)>();
        foreach (var (w, h) in images)
        {
            while (!(x + w <= width && y + h <= MaxSize))
            {
                if (x < 1)
                    return null;
                (y, x) = (maxY, 0);
            }
            positions.Add((x, y));
            maxY = Math.Max(maxY, y + h);
            x += w;
            maxX = Math.Max(maxX, x);
        }
        return (PowerOfTwo(maxX), PowerOfTwo(maxY), positions);
    }

    private static int PowerOfTwo(int v)
    {
        var p = 1;
        while (p < v)
            p *= 2;
        return p;
    }

    // 181e91330: u32 offset to the sequences (8, 0 with none) and their count; 32-byte headers (id = the running
    // index, +4 clamp, +5 forced alpha crop, +6 / +7 the rgb / alpha kinds, frames offset and count, total time,
    // name offset, float params offset and count); per sequence its name ("%d" of its number) with its NUL, then,
    // aligned to 4, its frames (time, image offset, 1) and each frame's image (cropped then uncropped corners).
    // Offsets count from their own field. A clamped sequence's last frame (of more than one) takes time 0.
    private static byte[] WriteSheet(List<Sequence> sequences, List<string> names, List<(byte[] Rgba, int W, int H)> images,
        List<(int X, int Y)> positions, int atlasW, int atlasH, string scriptPath)
    {
        var buffer = new List<byte>();
        void Align() { while (buffer.Count % 4 != 0) buffer.Add(0); }
        int Reserve(int n) { var at = buffer.Count; buffer.AddRange(new byte[n]); return at; }
        void U32(int at, uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); for (var i = 0; i < 4; i++) buffer[at + i] = b[i]; }
        void F32(int at, float v) => U32(at, BitConverter.SingleToUInt32Bits(v));

        Align();
        var head = Reserve(8);
        Align();
        var headers = Reserve(sequences.Count * 32);
        U32(head, sequences.Count == 0 ? 0u : (uint)(headers - head));
        U32(head + 4, (uint)sequences.Count);
        for (var s = 0; s < sequences.Count; s++)
        {
            var seq = sequences[s];
            var h = headers + (s * 32);
            U32(h, (uint)s);
            buffer[h + 4] = (byte)(seq.Loop ? 0 : 1);
            var name = System.Text.Encoding.ASCII.GetBytes(seq.Number.ToString(CultureInfo.InvariantCulture) + "\0");
            var nameAt = Reserve(name.Length);
            for (var i = 0; i < name.Length; i++)
                buffer[nameAt + i] = name[i];
            U32(h + 20, (uint)(nameAt - (h + 20)));
            Align();
            var frames = Reserve(seq.Frames.Count * 12);
            if (seq.Frames.Count > 0)
            {
                U32(h + 8, (uint)(frames - (h + 8)));
                U32(h + 12, (uint)seq.Frames.Count);
            }
            var total = 0f;
            for (var f = 0; f < seq.Frames.Count; f++)
            {
                var time = seq.Frames[f].Time;
                if (!seq.Loop && f == seq.Frames.Count - 1 && seq.Frames.Count != 1)
                    time = 0f;
                total = time + total;
                var fr = frames + (f * 12);
                F32(fr, time);
                Align();
                var img = Reserve(32);
                U32(fr + 4, (uint)(img - (fr + 4)));
                U32(fr + 8, 1);
                var index = names.IndexOf(seq.Frames[f].Image);
                var (_, w, hgt) = images[index];
                var (x, y) = positions[index];
                float U(int v) => ((float)v + 0.5f) / atlasW;
                float V(int v) => ((float)v + 0.5f) / atlasH;
                float u0 = U(x), v0 = V(y), u1 = U(w + x - 1), v1 = V(hgt + y - 1);
                if (u1 < u0 || v1 < v0)
                    (u1, v1) = (u0, v0);
                F32(img, u0); F32(img + 4, v0); F32(img + 8, u1); F32(img + 12, v1);
                F32(img + 16, U(x)); F32(img + 20, V(y)); F32(img + 24, U(w + x - 1)); F32(img + 28, V(hgt + y - 1));
            }
            if (total == 0f && seq.Frames.Count > 0)
                throw new InvalidOperationException($"{scriptPath}: failed to write SHT - the total sequence length of sequence {seq.Number} was 0");
            F32(h + 16, total);
        }
        return [.. buffer];
    }

    // 181e9f5e0, the lines this port measures. Words split on spaces; sequences numbered 0, 1, ... in order.
    private static List<Sequence> Parse(string text, string scriptPath)
    {
        var sequences = new List<Sequence>();
        Sequence? current = null;
        var line = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            line++;
            var words = raw.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                continue;
            var cmd = words[0];
            string Where() => $"{scriptPath} line {line}";
            if (words.Length == 1 && cmd.Equals("loop", StringComparison.OrdinalIgnoreCase))
            {
                (current ?? throw new NotSupportedException($"{Where()}: loop before any sequence is not measured")).Loop = true;
            }
            else if (words.Length == 1 && cmd.Equals("clamp", StringComparison.OrdinalIgnoreCase))
            {
                (current ?? throw new NotSupportedException($"{Where()}: clamp before any sequence is not measured")).Loop = false;
            }
            else if (words.Length == 2 && cmd.Equals("packmode", StringComparison.OrdinalIgnoreCase))
            {
                if (!words[1].Equals("rgba", StringComparison.OrdinalIgnoreCase) && !words[1].Equals("flat", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException($"{Where()}: packmode {words[1]} is not ported");
            }
            else if (cmd.Equals("sequence", StringComparison.OrdinalIgnoreCase) || cmd.Equals("sequence-rgba", StringComparison.OrdinalIgnoreCase))
            {
                if (words.Length != 2 || !int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    throw new NotSupportedException($"{Where()}: \"{raw.Trim()}\" (sequence options such as alphacrop) is not ported");
                if (number != sequences.Count)
                    throw new InvalidOperationException($"{Where()}: sequence {number} out of order");
                current = new Sequence { Number = number };
                sequences.Add(current);
            }
            else if (cmd.Equals("frame", StringComparison.OrdinalIgnoreCase))
            {
                if (current is null)
                    throw new InvalidOperationException($"{Where()}: trying to add a frame when there is no current sequence");
                if (words.Length != 3 || words[1].Contains(',') || words[1].Contains('{'))
                    throw new NotSupportedException($"{Where()}: \"{raw.Trim()}\" (several images, channel swizzles or noalphacrop) is not ported");
                if (!float.TryParse(words[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var time))
                    throw new NotSupportedException($"{Where()}: frame time \"{words[2]}\" is not measured");
                current.Frames.Add(new Frame(words[1], time));
            }
            else
                throw new NotSupportedException($"{Where()}: \"{raw.Trim()}\" is not ported (hcrop, vcrop, clamp-extendlastframe, layout_owner, ga_frame and decal params among them)");
        }
        return sequences;
    }

    // Whether the file stores an alpha channel: a PNG of colour type 6, or a 32-bit TGA.
    private static bool HasAlphaChannel(byte[] bytes, string name)
    {
        if (bytes.Length > 25 && bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G')
            return bytes[25] == 6;
        if (name.EndsWith(".tga", StringComparison.OrdinalIgnoreCase) && bytes.Length > 17)
            return bytes[16] == 32;
        return false;
    }

    private static bool TransparentEdge(byte[] rgba, int w, int h)
    {
        bool Row(int y) { for (var x = 0; x < w; x++) if (rgba[(((y * w) + x) * 4) + 3] != 0) return false; return true; }
        bool Column(int x) { for (var y = 0; y < h; y++) if (rgba[(((y * w) + x) * 4) + 3] != 0) return false; return true; }
        return Row(0) || Row(h - 1) || Column(0) || Column(w - 1);
    }
}

using System.IO.Hashing;
using Source2.Compiler.RcTexture;
using ValveKeyValue;
using Source2.Compiler.KeyValues;

namespace Source2.Compiler.Materials;

/// <summary>
/// A material's generated texture to its <c>.vtex_c</c>, as resourcecompiler writes the child
/// (docs/MATERIALS.md): the inputs packed channel by channel into one image, the shared texture
/// build (<see cref="VtexCompiler"/>), and the RED2 of a child. Mip algorithms and image
/// processors not measured yet are refused.
/// </summary>
internal static class ChildTextureCompiler
{
    /// <summary>Compile one child.</summary>
    /// <param name="texture">The generated texture.</param>
    /// <param name="find">An image's search path and bytes, from the first content mount that has it.</param>
    /// <param name="firstSearchPath">The first mount's search path, where RC records an absent file.</param>
    /// <param name="vendor">Whose BC7 to reproduce.</param>
    public static byte[] Compile(GeneratedTexture texture, Func<string, (string SearchPath, byte[] Bytes)?> find,
        string firstSearchPath, Bc7Vendor vendor)
    {
        RcTextureChannels.Check(texture, texture.ChildPath);

        // Every distinct image, with its .txt sibling (RC's image settings). A [r g b a] input reads no file
        // (ReadFromFile, 18013a2e0, hands it to CreateFramesFromColor first): a 1x1 frame, no dependency and no
        // argument of its own (dkr_remix vines01's g_tMetalness child, door_wood21's colour child, RC).
        var files = texture.Inputs.Select(i => i.FileName).Distinct().Where(f => !f.StartsWith('[')).ToList();
        var images = new Dictionary<string, (string SearchPath, byte[] Bytes)>(StringComparer.Ordinal);
        var decoded = new Dictionary<string, (byte[] Rgba, int Width, int Height)>(StringComparer.Ordinal);
        foreach (var constant in texture.Inputs.Select(i => i.FileName).Where(f => f.StartsWith('[')))
            decoded[constant] = ([], 1, 1);
        // A .mks input is a sheet (CTextureObject::ReadFromFile 18013a2e0 -> Texture_GenerateSheetData 1801335f0): its
        // atlas is the input image, its SHEET goes into DATA, and its frame images are extra dependencies without a
        // .txt (RcSheet; Valve's sheet_probe_1127). A sheet beside other images is illegal ("Trying to combine a
        // non-sheet image ... with a sheet image").
        byte[]? sheet = null;
        var sheetImages = new List<EditInfo.Input>();
        var frames = new Dictionary<string, RcMipChain.Level>(StringComparer.Ordinal);
        if (files.Any(IsSheet) && (files.Count != 1 || texture.Inputs.Any(i => i.FileName.StartsWith('['))))
            throw new InvalidOperationException($"{texture.ChildPath}: a sheet combined with another image is illegal (18013a2e0)");
        foreach (var file in files)
        {
            images[file] = find(file) ?? throw new InvalidOperationException($"{file} (for {texture.ChildPath}) was not found.");
            var txt = EditInfo.SettingsFile(file);
            if (find(txt) is { } settings && !IsEmptySettings(settings.Bytes))
                throw new InvalidOperationException($"{txt} sets image settings, which this compiler has not measured yet.");
            if (IsSheet(file))
            {
                var folder = file.Contains('/') ? file[..(file.LastIndexOf('/') + 1)] : "";
                var built = RcSheet.Build(System.Text.Encoding.UTF8.GetString(images[file].Bytes), file, name =>
                {
                    if (find(folder + name) is not { } frame)
                        return null;
                    sheetImages.Add(EditInfo.Input.Read(folder + name, frame.SearchPath, frame.Bytes));
                    return frame.Bytes;
                });
                decoded[file] = ([], built.Width, built.Height);
                frames[file] = new RcMipChain.Level(built.Width, built.Height, built.Rgba);
                sheet = built.Sheet;
            }
            else
                decoded[file] = VtexCompiler.DecodeRgba(images[file].Bytes, file);
        }

        var (levels, srgb, maxMips, reflectivity) = RcTextureChannels.Build(texture, decoded, vendor, texture.ChildPath, frames: frames);
        // A sheet's minimum mip size (RcSheet.LevelCap) limits the stored levels; the reflectivity still comes from the
        // whole chain (sheet_probe3_1127: Valve's red is the 1x1 level's (A + B) / 2, not the 8x4 level's lane sum).
        if (sheet is not null)
            maxMips = Math.Min(maxMips, RcSheet.LevelCap(decoded[files[0]].Width, decoded[files[0]].Height));

        var format = texture.OutputFormat;
        // "Found DXT5 texture with solid 255 alpha! Saving as a DXT1!" (180133da0, every texture compile).
        if (format == "DXT5" && RcTextureChannels.AlphaIsSolid(levels.Take(VtexCompiler.StoredMips(levels, format, maxMips))))
            format = "DXT1";
        var first = decoded[texture.Inputs[0].FileName];
        var (data, stored, _) = VtexCompiler.BuildTexture(levels, format, srgb,
            noLod: false, maxMips, vendor, (first.Width, first.Height), reflectivity, sheet);
        return VtexCompiler.WriteTexture(BuildRed2(texture, files, images, find, firstSearchPath, sheetImages, sheet is not null), data, stored);
    }

    private static bool IsSheet(string file) => file.EndsWith(".mks", StringComparison.OrdinalIgnoreCase);

    // core's default_normal.txt: "settings" { }.
    private static bool IsEmptySettings(byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes).Replace("\"", "").Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return text is ["settings", "{", "}"];
    }

    // A child's RED2: no input dependencies of its own; the images and their .txt as additional
    // ones; the texture compiler's arguments with the logical CRC as the override fingerprint.
    private static KVObject BuildRed2(GeneratedTexture texture, IReadOnlyList<string> files,
        IReadOnlyDictionary<string, (string SearchPath, byte[] Bytes)> images,
        Func<string, (string SearchPath, byte[] Bytes)?> find, string firstSearchPath, IReadOnlyList<EditInfo.Input> sheetImages, bool sheet)
    {
        var root = KVObject.Collection();
        root.Add("m_InputDependencies", KVObject.Array());
        var deps = new List<EditInfo.Input>();
        foreach (var file in files)
        {
            deps.Add(EditInfo.Input.Read(file, images[file].SearchPath, images[file].Bytes));
            var txt = EditInfo.SettingsFile(file);
            deps.Add(find(txt) is { } t
                ? new EditInfo.Input(txt, t.SearchPath, System.IO.Hashing.Crc32.HashToUInt32(t.Bytes), true, true)
                : EditInfo.Input.Absent(txt, firstSearchPath));
        }
        deps.AddRange(sheetImages);
        root.Add("m_AdditionalInputDependencies", EditInfo.Inputs(EditInfo.ByPath(deps)));
        // lightmapMaxResolution is asked for (18013a2e0) only when an image file is read.
        root.Add("m_ArgumentDependencies", EditInfo.Arguments(EditInfo.TextureArguments(files, texture.LogicalCrc, readsImage: files.Count > 0)));

        var special = new Dictionary<string, Source2ContainerAuthor.SpecialDep>(StringComparer.OrdinalIgnoreCase);
        foreach (var dep in Source2ContainerAuthor.TextureBaseDeps.Concat(RcTextureChannels.Deps(texture)))
            special[dep.Name] = dep;
        // GenerateSheetData's version (1801335f0: "Texture Compiler Version GenerateSheetData", 5).
        if (sheet)
            special["Texture Compiler Version GenerateSheetData"] = new("Texture Compiler Version GenerateSheetData", "CompileTexture", 5);
        root.Add("m_SpecialDependencies", EditInfo.SpecialDependencies(special.Values));
        EditInfo.AddTail(root, EditInfo.Searchable(child: true));
        return PackageContainerAuthor.NarrowIntegers(root);
    }

}

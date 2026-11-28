using Source2.Compiler.Compiling;
using Source2.Compiler.Materials;
using Xunit;
using Xunit.Abstractions;

namespace Source2.Compiler.Tests;

/// <summary>
/// Exploration (<c>MATSWEEP=addon1;addon2</c>): every .vmat of each named addon's content tree through
/// <see cref="MaterialCompiler"/> without children, the failures counted by message (a refusal that a real
/// material reaches, such as CheckFreeCombos' walk over the free static combos, ledger 411).
/// </summary>
public class MaterialSweepProbe(ITestOutputHelper output)
{
    [Fact]
    public void Explore()
    {
        if (Environment.GetEnvironmentVariable("MATSWEEP") is not { Length: > 0 } list || CS2Fixtures.StockPak() is not { } pak)
            return;
        var csgo = Path.GetDirectoryName(pak)!;
        var game = Path.GetDirectoryName(Path.GetDirectoryName(csgo)!)!;
        var compiler = ResourceCompiler.CreateDefault();
        var failures = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        int total = 0, ok = 0, same = 0, differ = 0, childSame = 0, childDiffer = 0, noRef = 0;
        var only = Environment.GetEnvironmentVariable("MATSWEEP_ONLY");
        bool children = Environment.GetEnvironmentVariable("MATSWEEP_CHILDREN") == "1";
        var differing = new List<string>();
        foreach (var addon in list.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var root = Path.Combine(game, "content", "csgo_addons", addon);
            var content = new DirectoryContentSource(root);
            foreach (var file in Directory.EnumerateFiles(root, "*.vmat", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (only is { Length: > 0 } && !File.ReadAllText(file).Contains(only, StringComparison.Ordinal))
                    continue;
                total++;
                string? why = null;
                try
                {
                    var result = compiler.Compile(new CompileRequest(rel, File.ReadAllBytes(file))
                    {
                        SearchPath = "csgo_addons/" + addon,
                        Content = content,
                        Settings = new MaterialCompileSettings
                        {
                            ShaderPackage = Path.Combine(csgo, "shaders_pc_dir.vpk"),
                            Mounts = [new("csgo", new DirectoryContentSource(Path.Combine(game, "content", "csgo"))),
                                      new("core", new DirectoryContentSource(Path.Combine(game, "content", "core")))],
                            CompileChildren = children,
                        },
                    });
                    if (result.Succeeded)
                    {
                        ok++;
                        var gameRoot = Path.Combine(game, "game", "csgo_addons", addon);
                        var reference = Path.Combine(gameRoot, rel + "_c");
                        if (!File.Exists(reference))
                            noRef++;
                        else if (File.ReadAllBytes(reference).AsSpan().SequenceEqual(result.Output))
                            same++;
                        else
                        {
                            differ++;
                            differing.Add(addon + "/" + rel);
                        }
                        foreach (var child in result.Children)
                        {
                            var cref = Path.Combine(gameRoot, child.Path);
                            if (!File.Exists(cref))
                                continue;
                            if (File.ReadAllBytes(cref).AsSpan().SequenceEqual(child.Bytes))
                                childSame++;
                            else
                            {
                                childDiffer++;
                                differing.Add(addon + "/" + child.Path);
                            }
                        }
                    }
                    else
                        why = string.Join(" | ", result.Diagnostics);
                }
                catch (Exception e)
                {
                    why = e.GetType().Name + ": " + e.Message;
                }
                if (why is null)
                    continue;
                // Group by the message with the material's own path taken out.
                var key = why.Replace(rel, "<vmat>");
                if (key.Length > 220)
                    key = key[..220];
                if (!failures.TryGetValue(key, out var names))
                    failures[key] = names = [];
                names.Add(addon + "/" + rel);
            }
        }
        output.WriteLine($"{ok}/{total} compiled; vmat_c same {same}, differing {differ}, no reference {noRef}; children same {childSame}, differing {childDiffer}");
        foreach (var d in differing.Take(40))
            output.WriteLine("  differs: " + d);
        foreach (var (key, names) in failures.OrderByDescending(f => f.Value.Count))
            output.WriteLine($"{names.Count}  {key}  (e.g. {names[0]})");
    }

    /// <summary>
    /// Exploration (<c>MATPROBE=src;content dir;rc out</c>): every .vmat of a probe source folder, compiled as
    /// tools/re/texture/rc_probe.py compiled it (vpkstuff_rc_probe, the folder at the content dir), children included,
    /// against the files RC wrote (the out folder, shader defaults under _other/materials/default).
    /// </summary>
    [Fact]
    public void ProbeDir()
    {
        if (Environment.GetEnvironmentVariable("MATPROBE") is not { Length: > 0 } spec || CS2Fixtures.StockPak() is not { } pak)
            return;
        var parts = spec.Split(';');
        var (src, rel, rcOut) = (parts[0], parts[1].Trim('/'), parts[2]);
        var csgo = Path.GetDirectoryName(pak)!;
        var game = Path.GetDirectoryName(Path.GetDirectoryName(csgo)!)!;
        var addon = new MemoryContentSource();
        foreach (var f in Directory.GetFiles(src))
            addon.Add(rel + "/" + Path.GetFileName(f), File.ReadAllBytes(f));
        var compiler = ResourceCompiler.CreateDefault();
        foreach (var vmat in Directory.GetFiles(src, "*.vmat").Order(StringComparer.Ordinal))
        {
            var path = rel + "/" + Path.GetFileName(vmat);
            CompileResult result;
            try
            {
                result = compiler.Compile(new CompileRequest(path, File.ReadAllBytes(vmat))
                {
                    SearchPath = "csgo_addons/vpkstuff_rc_probe",
                    Content = addon,
                    Settings = new MaterialCompileSettings
                    {
                        ShaderPackage = Path.Combine(csgo, "shaders_pc_dir.vpk"),
                        Mounts = [new("csgo", new DirectoryContentSource(Path.Combine(game, "content", "csgo"))),
                                  new("core", new DirectoryContentSource(Path.Combine(game, "content", "core")))],
                        CompileChildren = true,
                    },
                });
            }
            catch (Exception e)
            {
                output.WriteLine($"{path}: {e.GetType().Name}: {e.Message}");
                continue;
            }
            if (!result.Succeeded)
            {
                output.WriteLine($"{path}: {string.Join(" | ", result.Diagnostics)}");
                continue;
            }
            string Verdict(string file, byte[] ours)
            {
                var name = Path.GetFileName(file);
                var reference = File.Exists(Path.Combine(rcOut, name)) ? Path.Combine(rcOut, name)
                    : Path.Combine(rcOut, "_other", file.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(reference))
                    return "NO REFERENCE";
                var theirs = File.ReadAllBytes(reference);
                if (theirs.AsSpan().SequenceEqual(ours))
                    return "same";
                int at = 0;
                while (at < Math.Min(theirs.Length, ours.Length) && theirs[at] == ours[at])
                    at++;
                return $"DIFFERS ({ours.Length} vs RC {theirs.Length} bytes, first at 0x{at:x})";
            }
            output.WriteLine($"{path}_c: {Verdict(path + "_c", result.Output!)}");
            // MATPROBE_OUT: our outputs written beside each other for a closer diff.
            if (Environment.GetEnvironmentVariable("MATPROBE_OUT") is { Length: > 0 } outDir)
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(Path.Combine(outDir, Path.GetFileName(path) + "_c"), result.Output!);
                foreach (var child in result.Children)
                    File.WriteAllBytes(Path.Combine(outDir, Path.GetFileName(child.Path)), child.Bytes);
            }
            foreach (var child in result.Children)
                output.WriteLine($"  {child.Path}: {Verdict(child.Path, child.Bytes)}");
        }
    }
}

using Xunit;
using System.Runtime.CompilerServices;
using Source2.Compiler.Compiling;

namespace Source2.Compiler.Tests;

/// <summary>Loads the installed CS2's gameinfo.gi into <see cref="GameInfo"/> once for the test assembly, as a compile
/// that knows the install does; with no install the snapshot stands in.</summary>
internal static class GameInfoFixture
{
    [ModuleInitializer]
    internal static void Load()
    {
        if (CS2Fixtures.StockPak() is { } pak)
            GameInfo.Load(Path.GetDirectoryName(Path.GetDirectoryName(pak)!)!);
    }
}

public class GameInfoTests
{
    [Fact]
    public void The_snapshot_matches_the_installed_gameinfo()
    {
        if (CS2Fixtures.StockPak() is not { } pak)
            return;
        var installed = File.ReadAllText(Path.Combine(Path.GetDirectoryName(pak)!, "gameinfo.gi"));
        GameInfo.Set(GameInfo.Cs2Snapshot);
        var snapshot = new Dictionary<string, string?>();
        foreach (var block in new[] { "ResourceCompiler/MeshCompiler", "ResourceCompiler/TextureCompiler", "SceneSystem", "RenderSystem" })
            foreach (var key in GameInfo.Node(block)!.Keys)
                snapshot[block + "/" + key] = GameInfo.Value(block + "/" + key);
        GameInfo.Set(installed);
        try
        {
            foreach (var (path, value) in snapshot)
                Assert.Equal(value, GameInfo.Value(path));
            foreach (var block in new[] { "ResourceCompiler/MeshCompiler", "ResourceCompiler/TextureCompiler" })
                Assert.Equal(GameInfo.Node(block)!.Keys.Order(), snapshot.Keys.Where(k => k.StartsWith(block + "/")).Select(k => k[(block.Length + 1)..]).Order());
        }
        finally
        {
            GameInfoFixture.Load();
        }
    }
}

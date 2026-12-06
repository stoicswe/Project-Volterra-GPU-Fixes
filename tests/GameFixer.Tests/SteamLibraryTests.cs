using GameFixer.Platform;
using GameFixer.Steam;
using Xunit;

namespace GameFixer.Tests;

public class SteamLibraryTests
{
    [Fact]
    public void FindsGamesInEveryLibrary()
    {
        using var env = new TestEnv();
        var second = Path.Combine(env.Root, "D_SteamLibrary");
        Directory.CreateDirectory(Path.Combine(second, "steamapps", "common"));
        env.AddLibrary(second);
        env.AddPeak();
        env.AddGame(111, "Other Game", "Other", library: second);

        var games = SteamLibrary.InstalledGames(env.SteamDir);
        Assert.Equal(new[] { "Other Game", "PEAK" }, games.Select(g => g.Name));
    }

    [Fact]
    public void MissingLibraryDriveIsSkippedAndLogged()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        env.AddLibrary(Path.Combine(env.Root, "unplugged"));
        env.AddPeak();
        Assert.Single(SteamLibrary.InstalledGames(env.SteamDir));
        Assert.True(log.Has("not found (unplugged drive?)"), log.Dump());
    }

    [Fact]
    public void BrokenLibraryListStillScansMainFolder()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\" { \"0\" {");
        env.AddPeak();
        Assert.Single(SteamLibrary.InstalledGames(env.SteamDir));
        Assert.True(log.Has(LogLevel.Warn, "libraryfolders.vdf unreadable"), log.Dump());
    }

    [Fact]
    public void BrokenManifestSkipsOnlyThatGame()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        env.AddPeak();
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "appmanifest_999.acf"), "\"AppState\" { \"appid\" \"999");
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "appmanifest_998.acf"), "\"Other\" { }");
        var games = SteamLibrary.InstalledGames(env.SteamDir);
        Assert.Equal("PEAK", Assert.Single(games).Name);
        Assert.True(log.Has("appmanifest_999.acf unreadable"), log.Dump());
        Assert.True(log.Has("appmanifest_998.acf: no AppState/appid"), log.Dump());
    }

    [Fact]
    public void ToolsAndUninstalledGamesAreHidden()
    {
        using var env = new TestEnv();
        env.AddGame(228980, "Steamworks Common Redistributables", "Steamworks Shared", unity: false);
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "appmanifest_5.acf"),
            "\"AppState\" { \"appid\" \"5\" \"name\" \"Gone\" \"installdir\" \"NotThere\" }");
        Assert.Empty(SteamLibrary.InstalledGames(env.SteamDir));
    }
}

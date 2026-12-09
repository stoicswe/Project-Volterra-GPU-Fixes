using GameFixer.Fixing;
using Xunit;

namespace GameFixer.Tests;

public class ProfileStoreTests
{
    [Fact]
    public void BundledProfilesAreValid()
    {
        using var log = new LogCapture();
        var store = new ProfileStore(TestEnv.RepoProfilesDir());
        Assert.True(store.HasOwnProfile(TestEnv.Peak));
        var peak = store.For(new GameInfo { AppId = TestEnv.Peak, Name = "PEAK", InstallDir = "" });
        Assert.Equal(5, peak.MaxLevel);
        Assert.Equal("-force-d3d11 -gpuCulling false", peak.Level(1).LaunchOptions);
        Assert.All(peak.Levels, l => Assert.NotNull(l.Wrapper));
        Assert.False(log.Has(Platform.LogLevel.Warn, "skipped"), log.Dump());
    }

    [Fact]
    public void UnknownGamesGetEngineDefaults()
    {
        var store = new ProfileStore(TestEnv.RepoProfilesDir());
        Assert.Equal("-force-d3d11", store.For(new GameInfo { AppId = 1, Name = "U", InstallDir = "", IsUnity = true }).Level(1).LaunchOptions);
        Assert.Equal("", store.For(new GameInfo { AppId = 1, Name = "O", InstallDir = "" }).Level(1).LaunchOptions);
    }

    [Fact]
    public void LevelIsClamped()
    {
        var store = new ProfileStore(TestEnv.RepoProfilesDir());
        var p = store.For(new GameInfo { AppId = TestEnv.Peak, Name = "PEAK", InstallDir = "" });
        Assert.Same(p.Levels[0], p.Level(0));
        Assert.Same(p.Levels[^1], p.Level(99));
    }

    [Fact]
    public void BrokenProfilesAreSkippedWithReason()
    {
        using var log = new LogCapture();
        var dir = Path.Combine(Path.GetTempPath(), "gf-prof-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "bad-json.json"), "{ \"name\": ");
            File.WriteAllText(Path.Combine(dir, "no-levels.json"), "{ \"name\": \"x\", \"steamAppIds\": [5], \"levels\": [] }");
            File.WriteAllText(Path.Combine(dir, "quotes.json"),
                "{ \"name\": \"q\", \"steamAppIds\": [6], \"levels\": [ { \"launchOptions\": \"-a \\\"b\\\"\" } ] }");
            File.WriteAllText(Path.Combine(dir, "a-good.json"), "{ \"name\": \"g\", \"steamAppIds\": [7], \"levels\": [ { } ] }");
            File.WriteAllText(Path.Combine(dir, "b-dup.json"), "{ \"name\": \"d\", \"steamAppIds\": [7], \"levels\": [ { } ] }");
            var store = new ProfileStore(dir);
            Assert.False(store.HasOwnProfile(5));
            Assert.False(store.HasOwnProfile(6));
            Assert.Equal("d", store.For(new GameInfo { AppId = 7, Name = "", InstallDir = "" }).Name);
            Assert.True(log.Has("bad-json.json skipped"), log.Dump());
            Assert.True(log.Has("no-levels.json skipped: no levels"), log.Dump());
            Assert.True(log.Has("quotes are not allowed"), log.Dump());
            Assert.True(log.Has("app 7 is in both"), log.Dump());
            Assert.Equal("", store.For(new GameInfo { AppId = 7, Name = "", InstallDir = "" }).Level(1).LaunchOptions);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MissingFolderFallsBackToBuiltInDefaults()
    {
        using var log = new LogCapture();
        var store = new ProfileStore("/definitely/not/here");
        Assert.Equal("-force-d3d11", store.For(new GameInfo { AppId = 1, Name = "", InstallDir = "", IsUnity = true }).Level(1).LaunchOptions);
        Assert.True(log.Has("not found; using built-in defaults"), log.Dump());
    }
}

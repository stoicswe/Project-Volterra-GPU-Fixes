using GameFixer.Fixing;
using GameFixer.Platform;
using GameFixer.Steam;
using Xunit;

namespace GameFixer.Tests;

public class GameFixServiceTests
{
    private static GameInfo Peak(GameFixService s) => s.Find(TestEnv.Peak) ?? throw new Xunit.Sdk.XunitException("PEAK not found");

    private static string[] WrapperFiles(string gameDir) =>
        GameInspector.ProxyDlls.Append(GameInspector.ConfigFileName).Select(f => Path.Combine(gameDir, f)).ToArray();

    // ---------------------------------------------------------- success paths

    [Fact]
    public void KnownGameIsFixedOnFirstLaunch()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        env.AddAccount();
        var s = env.Service();

        var (outcome, needSteam) = s.Refresh();

        Assert.True(outcome.Ok, outcome.UserSummary);
        Assert.Empty(outcome.Issues);
        Assert.True(s.State.For(TestEnv.Peak).Enabled);
        Assert.All(WrapperFiles(dir), f => Assert.True(File.Exists(f), f));
        var cfg = File.ReadAllText(Path.Combine(dir, "gpuwrap.json"));
        Assert.Contains(GameInspector.ConfigMarker, cfg);
        Assert.Contains("\"level\": 1", cfg);
        Assert.Contains("\"profile\": \"peak\"", cfg);
        Assert.Equal(4, s.Journal.Changes.Count(c => c.Kind == "FileAdded"));
        Assert.Equal(TestEnv.Peak, Assert.Single(needSteam).AppId);
        Assert.Empty(Directory.GetFiles(dir, "*.gamefixer-new"));
    }

    [Fact]
    public void LaunchOptionsAreAppliedWithSteamRestarted()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var cfg = env.AddAccount();
        env.System.SteamRunning = true;
        var s = env.Service();
        var (_, needSteam) = s.Refresh();

        var o = s.ApplyLaunchOptions(needSteam);

        Assert.True(o.Ok, o.UserSummary);
        Assert.Equal(1, env.System.ShutdownCalls);
        Assert.Equal(1, env.System.StartSteamCalls);
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(cfg, TestEnv.Peak));
        Assert.False(s.LaunchOptionsOutOfDate(Peak(s)));
    }

    [Fact]
    public void SteamNotRunningIsNotStarted()
    {
        using var env = new TestEnv();
        env.AddPeak();
        env.AddAccount();
        var s = env.Service();
        var (_, needSteam) = s.Refresh();
        Assert.True(s.ApplyLaunchOptions(needSteam).Ok);
        Assert.Equal(0, env.System.ShutdownCalls);
        Assert.Equal(0, env.System.StartSteamCalls);
    }

    [Fact]
    public void RefreshTwiceChangesNothing()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        env.AddAccount();
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);
        var times = WrapperFiles(dir).Select(File.GetLastWriteTimeUtc).ToArray();
        var journal = s.Journal.Changes.Count;

        var s2 = env.Service();
        var (o, need) = s2.Refresh();

        Assert.True(o.Ok);
        Assert.Empty(need);
        Assert.Equal(journal, s2.Journal.Changes.Count);
        Assert.Equal(times, WrapperFiles(dir).Select(File.GetLastWriteTimeUtc).ToArray());
    }

    [Fact]
    public void GameUpdateThatRemovedOurFilesIsRepaired()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        env.Service().Refresh();
        File.Delete(Path.Combine(dir, "d3d12.dll"));  // e.g. Steam "verify files"

        var o = env.Service().Refresh().Outcome;

        Assert.True(o.Ok);
        Assert.True(File.Exists(Path.Combine(dir, "d3d12.dll")));
    }

    [Fact]
    public void PlayersOwnLaunchOptionsAreKeptAndRestored()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var cfg = env.AddAccount();
        LaunchOptions.Set(cfg, TestEnv.Peak, "-windowed");
        var original = File.ReadAllText(cfg);
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);
        Assert.Equal("-force-d3d11 -gpuCulling false -windowed", LaunchOptions.Get(cfg, TestEnv.Peak));

        var g = Peak(s);
        var o = s.Disable(g, byUser: true).Merge(s.ApplyLaunchOptions(new[] { g }));

        Assert.True(o.Ok, o.UserSummary);
        Assert.Equal(original, File.ReadAllText(cfg));
    }

    [Fact]
    public void EveryLevelWritesItsOwnConfigAndTopLevelIsUnsupported()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var g = Peak(s);

        for (int level = 2; level <= 5; level++)
        {
            var o = s.Escalate(g, "test crash");
            Assert.True(o.Ok, o.UserSummary);
            Assert.Equal(level, s.State.For(g.AppId).Level);
            Assert.Contains($"\"level\": {level}", File.ReadAllText(Path.Combine(dir, "gpuwrap.json")));
            if (level == 4) Assert.Contains("\"d3d11On12\": true", File.ReadAllText(Path.Combine(dir, "gpuwrap.json")));
        }
        Assert.Contains("\"softwareGpu\": true", File.ReadAllText(Path.Combine(dir, "gpuwrap.json")));

        var last = s.Escalate(g, "still crashing");
        Assert.True(last.Has(Problem.NoStrongerFix));
        Assert.True(s.State.For(g.AppId).Unsupported);
        Assert.Contains("isn't supported yet", s.Describe(g));
        Assert.Contains("Save a report", last.UserSummary);
    }

    [Fact]
    public void UndoEverythingPutsThePcBack()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        var cfg = env.AddAccount();
        var original = File.ReadAllText(cfg);
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);
        Assert.True(env.System.Autostart.ContainsKey(GameFixService.WatcherAutostartName));

        var o = s.UndoEverything(restartSteam: false);

        Assert.True(o.Ok, o.UserSummary);
        Assert.All(WrapperFiles(dir), f => Assert.False(File.Exists(f), f));
        Assert.Equal(original, File.ReadAllText(cfg));
        Assert.Empty(env.System.Autostart);
        Assert.Empty(s.Journal.Changes);
        Assert.Equal(1, env.System.StopWatcherCalls);

        // Undone games stay undone.
        var again = env.Service();
        again.Refresh();
        Assert.False(again.State.For(TestEnv.Peak).Enabled);
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll")));
    }

    // ------------------------------------------------------- limited (notes)

    [Fact]
    public void AntiCheatGameGetsLaunchOptionsOnly()
    {
        using var env = new TestEnv();
        var dir = env.AddGame(TestEnv.Peak, "PEAK", "PEAK", antiCheat: "EasyAntiCheat");
        var cfg = env.AddAccount();
        var s = env.Service();
        var (o, need) = s.Refresh();
        o.Merge(s.ApplyLaunchOptions(need));

        Assert.True(o.Ok);
        Assert.True(o.Has(Problem.AntiCheat));
        Assert.Contains("anti-cheat", o.UserSummary);
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll")));
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(cfg, TestEnv.Peak));
    }

    [Fact]
    public void OtherModIsNeverOverwritten()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        File.WriteAllText(Path.Combine(dir, "dxgi.dll"), "ReShade");
        var s = env.Service();
        var o = s.Refresh().Outcome;

        Assert.True(o.Has(Problem.AnotherMod));
        Assert.Equal("ReShade", File.ReadAllText(Path.Combine(dir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "d3d12.dll")));
        Assert.Contains("another mod", s.Describe(Peak(s)));
    }

    [Fact]
    public void ForeignConfigFileIsNeverOverwritten()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        File.WriteAllText(Path.Combine(dir, "gpuwrap.json"), "{ \"someone\": \"else\" }");
        var o = env.Service().Refresh().Outcome;
        Assert.True(o.Has(Problem.AnotherMod));
        Assert.Equal("{ \"someone\": \"else\" }", File.ReadAllText(Path.Combine(dir, "gpuwrap.json")));
    }

    [Fact]
    public void ArmNativeGameGetsLaunchOptionsOnly()
    {
        using var env = new TestEnv();
        var dir = env.AddGame(TestEnv.Peak, "PEAK", "PEAK", machine: GameInspector.MachineArm64);
        var o = env.Service().Refresh().Outcome;
        Assert.True(o.Ok);
        Assert.True(o.Has(Problem.NotX64));
        Assert.False(File.Exists(Path.Combine(dir, "d3d12.dll")));
    }

    // ------------------------------------------------------------- failures

    [Fact]
    public void NoSteamIsExplained()
    {
        using var env = new TestEnv();
        env.System.SteamDir = null;
        var o = env.Service().Refresh().Outcome;
        Assert.False(o.Ok);
        Assert.True(o.Has(Problem.SteamNotFound));
        Assert.Contains("Steam isn't installed", o.UserSummary);
    }

    [Fact]
    public void MissingPayloadInstallsNothing()
    {
        using var env = new TestEnv(withPayload: false);
        var dir = env.AddPeak();
        using var log = new LogCapture();
        var o = env.Service().Refresh().Outcome;

        Assert.True(o.Has(Problem.WrapperPayloadMissing));
        Assert.Contains("Reinstall Game Fixer", o.UserSummary);
        Assert.Empty(Directory.GetFiles(dir, "*.dll").Where(f => !f.EndsWith("UnityPlayer.dll")));
        Assert.True(log.Has(LogLevel.Warn, "WrapperPayloadMissing"), log.Dump());
    }

    [Fact]
    public void FailedCopyLeavesNoHalfInstalledFiles()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        // A folder where the staging file for d3d12.dll must go makes that copy fail.
        Directory.CreateDirectory(Path.Combine(dir, "d3d12.dll.gamefixer-new"));
        using var log = new LogCapture();

        var o = env.Service().Refresh().Outcome;

        Assert.False(o.Ok);
        Assert.Contains(o.Issues, i => i.Problem is Problem.DiskError or Problem.NoPermission or Problem.FilesInUse);
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "d3d11.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll.gamefixer-new")));
        Assert.True(log.Has("nothing changed"), log.Dump());
    }

    [Fact]
    public void SteamThatWontCloseChangesNothing()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var cfg = env.AddAccount();
        var before = File.ReadAllText(cfg);
        env.System.SteamRunning = true;
        env.System.ShutdownWorks = false;
        var s = env.Service();

        var o = s.ApplyLaunchOptions(s.Refresh().NeedSteam);

        Assert.True(o.Has(Problem.SteamWouldNotClose));
        Assert.Contains("Close Steam yourself", o.UserSummary);
        Assert.Equal(before, File.ReadAllText(cfg));
        Assert.Equal(0, env.System.StartSteamCalls);
    }

    [Fact]
    public void OneDamagedSteamAccountDoesNotBlockTheOthers()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var good = env.AddAccount("111");
        var odd = env.AddAccount("222", "\"UserLocalConfigStore\" { \"Software\" { } }");
        var broken = env.AddAccount("333", "\"UserLocalConfigStore\" { \"Software\"");
        var s = env.Service();

        var o = s.ApplyLaunchOptions(s.Refresh().NeedSteam);

        Assert.True(o.Has(Problem.SteamConfigUnrecognized));
        Assert.True(o.Has(Problem.SteamConfigUnreadable));
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(good, TestEnv.Peak));
        Assert.Equal("\"UserLocalConfigStore\" { \"Software\" { } }", File.ReadAllText(odd));
        Assert.Equal("\"UserLocalConfigStore\" { \"Software\"", File.ReadAllText(broken));
    }

    [Fact]
    public void PlayerEditAfterUsIsRespectedOnUndo()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var cfg = env.AddAccount();
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);
        LaunchOptions.Set(cfg, TestEnv.Peak, "-my-own-choice");
        using var log = new LogCapture();

        var o = s.UndoEverything(restartSteam: false);

        Assert.True(o.Ok);
        Assert.Equal("-my-own-choice", LaunchOptions.Get(cfg, TestEnv.Peak));
        Assert.True(log.Has("changed since we set them"), log.Dump());
    }

    [Fact]
    public void UndoWithSteamStuckStillRemovesFiles()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        var cfg = env.AddAccount();
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);
        env.System.SteamRunning = true;
        env.System.ShutdownWorks = false;

        var o = s.UndoEverything(restartSteam: true);

        Assert.False(o.Ok);
        Assert.True(o.Has(Problem.UndoIncomplete));
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll")));
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(cfg, TestEnv.Peak));
        Assert.Single(s.Journal.Changes, c => c.Kind == "LaunchOptions");  // kept for the retry

        env.System.ShutdownWorks = true;
        Assert.True(s.UndoEverything(restartSteam: false).Ok);
        Assert.Null(LaunchOptions.Get(cfg, TestEnv.Peak));
    }

    [Fact]
    public void FileReplacedByGameUpdateIsLeftAlone()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        var s = env.Service();
        s.Refresh();
        File.WriteAllText(Path.Combine(dir, "d3d12.dll"), "the game's own file now");

        Assert.True(s.UndoEverything(false).Ok);
        Assert.Equal("the game's own file now", File.ReadAllText(Path.Combine(dir, "d3d12.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "dxgi.dll")));
    }

    [Fact]
    public void DamagedStateFileStartsFreshAndIsKept()
    {
        using var env = new TestEnv();
        env.AddPeak();
        Directory.CreateDirectory(env.Layout.DataDir);
        File.WriteAllText(env.Layout.StateFile, "{ not json");
        using var log = new LogCapture();

        var s = env.Service();
        var o = s.Refresh().Outcome;

        Assert.True(o.Ok);
        Assert.True(File.Exists(env.Layout.StateFile + ".broken"));
        Assert.True(log.Has(LogLevel.Warn, "unreadable, starting fresh"), log.Dump());
        Assert.True(s.State.For(TestEnv.Peak).Enabled);
    }

    [Fact]
    public void DamagedJournalIsReportedOnUndo()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(env.Layout.DataDir);
        File.WriteAllText(env.Layout.UserJournalFile, "[ { \"Kind\": ");
        using var log = new LogCapture();
        var s = env.Service();

        Assert.True(s.Journal.WasDamaged);
        var o = s.UndoEverything(false);
        Assert.True(o.Has(Problem.UndoIncomplete));
        Assert.True(File.Exists(env.Layout.UserJournalFile + ".broken"));
        Assert.True(log.Has(LogLevel.Error, "can't be undone automatically"), log.Dump());
    }

    [Fact]
    public void AutostartFailureDoesNotBlockTheFix()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        env.System.AutostartThrows = true;
        using var log = new LogCapture();
        var s = env.Service();
        s.Refresh();
        var o = s.Enable(Peak(s), 1, byUser: true);
        Assert.True(o.Ok);
        Assert.True(File.Exists(Path.Combine(dir, "d3d12.dll")));
        Assert.True(log.Has(LogLevel.Warn, "could not set up the crash watcher"), log.Dump());
    }

    // ------------------------------------------------------- crash handling

    [Fact]
    public void NormalExitNeedsNoResponse()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        Assert.Null(s.HandleRun(Peak(s), CrashVerdict.Normal("ran 600s; exit code 0x00000000")));
        Assert.Equal(1, s.State.For(TestEnv.Peak).Level);
    }

    [Fact]
    public void CrashMovesOneStepUp()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var r = s.HandleRun(Peak(s), new CrashVerdict(true, false, "crashed (exit code 0xC0000005)", "detail"));
        Assert.NotNull(r);
        Assert.StartsWith("Applied a stronger fix to PEAK", r!.Title);
        Assert.Equal(2, s.State.For(TestEnv.Peak).Level);
        Assert.Equal("crashed (exit code 0xC0000005)", s.State.For(TestEnv.Peak).LastCrashReason);
    }

    [Fact]
    public void WrapperThatBreaksStartupIsTurnedOffForThatGame()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        var cfg = env.AddAccount();
        var s = env.Service();
        s.ApplyLaunchOptions(s.Refresh().NeedSteam);

        var r = s.HandleRun(Peak(s), new CrashVerdict(true, true, "game didn't start: a DLL failed to start", "detail"));

        Assert.NotNull(r);
        Assert.Contains("couldn't start with crash protection", r!.Title);
        Assert.Contains("launch options are still on", r.Message);
        Assert.All(WrapperFiles(dir), f => Assert.False(File.Exists(f), f));
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(cfg, TestEnv.Peak));
        Assert.Equal(1, s.State.For(TestEnv.Peak).Level);  // not escalated

        var later = env.Service();
        later.Refresh();
        Assert.False(File.Exists(Path.Combine(dir, "d3d12.dll")));  // stays off
        Assert.Contains("stopped the game from starting", later.Describe(later.Find(TestEnv.Peak)!));
    }

    [Fact]
    public void WithoutAutoEscalateTheCrashIsOnlyRecorded()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        s.State.AutoEscalate = false;
        var r = s.HandleRun(Peak(s), new CrashVerdict(true, false, "GPU reset", "detail"));
        Assert.Contains("Try a stronger fix", r!.Message);
        Assert.Equal(1, s.State.For(TestEnv.Peak).Level);
        Assert.Equal(1, s.State.For(TestEnv.Peak).CrashesAtCurrentLevel);
    }

    [Fact]
    public void CrashAtTopLevelSaysNotSupported()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        s.Enable(Peak(s), s.ProfileFor(Peak(s)).MaxLevel, byUser: false);
        var r = s.HandleRun(Peak(s), new CrashVerdict(true, false, "GPU reset", "detail"));
        Assert.Contains("still crashes", r!.Title);
        Assert.True(s.State.For(TestEnv.Peak).Unsupported);
    }
}

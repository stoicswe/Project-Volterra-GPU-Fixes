using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

/// <summary>
/// The whole PC going down while a game runs (real PEAK case, Dec 8 2026: black
/// screen, then Windows restarted; System log had Kernel-Power 41 + EventLog 6008,
/// no 4101 and no BugCheck 1001). The watcher never sees the game end, so the run
/// is found in running.json at the next login.
/// </summary>
public class SystemCrashTests
{
    private static (TestEnv env, GameFixService s, GameInfo g) Setup(int level = 4)
    {
        var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var g = s.Find(TestEnv.Peak)!;
        Assert.True(s.Enable(g, level, byUser: true).Ok);
        return (env, s, g);
    }

    private static TrackedRun Started(int minutesAgo, int level = 4) =>
        new(TestEnv.Peak, 4242, DateTime.UtcNow.AddMinutes(-minutesAgo), level);

    private static void WritePlayerLog(TestEnv env, GameInfo g, string text)
    {
        var dir = env.Detector().UnityLogDir(g.UnityCompany!, g.UnityProduct!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Player.log"), text);
    }

    // ------------------------------------------------------------- detector

    [Fact]
    public void NoRestartSinceTheGameStartedTellsNothing()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        env.System.BootUtc = DateTime.UtcNow.AddHours(-3);
        Assert.Null(env.Detector().EvaluateInterrupted(g, Started(10)));
    }

    [Fact]
    public void UnknownBootTimeTellsNothing()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        env.System.BootUtc = null;
        Assert.Null(env.Detector().EvaluateInterrupted(g, Started(10)));
    }

    [Fact]
    public void KernelPower41AfterTheStartIsAWholePcCrash()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        var boot = DateTime.UtcNow.AddMinutes(-4);
        env.System.BootUtc = boot;
        env.System.SystemCrashes.Add(new SystemCrashEvent(boot.AddSeconds(20), "Kernel-Power 41 (rebooted without shutting down)", 0));
        env.System.SystemCrashes.Add(new SystemCrashEvent(boot.AddSeconds(27), "EventLog 6008 (unexpected shutdown)", 0));
        env.System.SystemCrashes.Add(new SystemCrashEvent(DateTime.UtcNow.AddDays(-3), "Kernel-Power 41 (rebooted without shutting down)", 0));
        WritePlayerLog(env, g, "Spawning local player object.\nStopped loading without first destroying loading screen\n");

        var v = env.Detector().EvaluateInterrupted(g, Started(8))!;

        Assert.True(v.Crashed);
        Assert.True(v.SystemCrash);
        Assert.False(v.WrapperSuspect);
        Assert.StartsWith(CrashDetector.SystemCrashReason, v.Reason);
        Assert.Contains("no stop code", v.Reason);
        Assert.Contains("Stopped loading without first destroying loading screen", v.Detail);
        Assert.Contains("fix level 4", v.Detail);
        Assert.DoesNotContain(DateTime.UtcNow.AddDays(-3).ToString("yyyy-MM-dd"), v.Detail);  // old event ignored
    }

    [Fact]
    public void StopCodeIsPreferredAndNamed()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        var boot = DateTime.UtcNow.AddMinutes(-4);
        env.System.BootUtc = boot;
        env.System.SystemCrashes.Add(new SystemCrashEvent(boot.AddSeconds(20), "Kernel-Power 41", 0));
        env.System.SystemCrashes.Add(new SystemCrashEvent(boot.AddSeconds(40), "BugCheck 1001", 0x116));

        var v = env.Detector().EvaluateInterrupted(g, Started(8))!;

        Assert.True(v.SystemCrash);
        Assert.Contains("0x116 VIDEO_TDR_FAILURE", v.Reason);
    }

    [Fact]
    public void NormalRestartWithTheGameOpenIsNotACrash()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        env.System.BootUtc = DateTime.UtcNow.AddMinutes(-4);

        var v = env.Detector().EvaluateInterrupted(g, Started(8))!;

        Assert.False(v.Crashed, v.Detail);
        Assert.False(v.SystemCrash);
        Assert.Contains("restarted or shut down normally", v.Detail);
    }

    [Fact]
    public void UnreadableEventLogFallsBackToTheGamesLog()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        env.System.BootUtc = DateTime.UtcNow.AddMinutes(-4);
        env.System.SystemCrashesThrow = true;

        WritePlayerLog(env, g, "Spawning local player object.\n");
        var v = env.Detector().EvaluateInterrupted(g, Started(8))!;
        Assert.True(v.SystemCrash, v.Detail);

        WritePlayerLog(env, g, "Spawning local player object.\nCleanup mono\n");
        Assert.False(env.Detector().EvaluateInterrupted(g, Started(8))!.Crashed);
    }

    // -------------------------------------------------------------- response

    private static CrashVerdict SystemCrash() =>
        new(true, false, $"{CrashDetector.SystemCrashReason} (Kernel-Power 41: no stop code)", "detail", SystemCrash: true);

    [Fact]
    public void WholePcCrashStepsDownAndCapsAutomaticEscalation()
    {
        var (env, s, g) = Setup(level: 4);
        using var _e = env;

        var r = s.HandleRun(g, SystemCrash())!;

        var st = s.State.For(TestEnv.Peak);
        Assert.Equal(3, st.Level);
        Assert.Equal(4, st.SystemCrashLevel);
        Assert.Equal(1, st.SystemCrashes);
        Assert.Contains("restarted", r.Title);
        Assert.Contains("back to fix level 3", r.Message);
        Assert.Contains("\"level\": 3", File.ReadAllText(Path.Combine(Path.GetDirectoryName(g.ExePath)!, "gpuwrap.json")));
        Assert.Contains("Level 4 restarted the PC before", s.Describe(g));

        // The player can still choose it by hand.
        Assert.True(s.Escalate(g, "player asked for a stronger fix", byUser: true).Ok);
        Assert.Equal(4, st.Level);
        s.Enable(g, 3, byUser: true);

        // An ordinary crash at level 3 must not climb back to the level that took
        // Windows down; PEAK's software level (5) is the next safe step.
        var again = s.HandleRun(g, new CrashVerdict(true, false, "crashed (exit code 0xC0000005)", "detail"))!;
        Assert.StartsWith("Applied a stronger fix", again.Title);
        Assert.Equal(5, st.Level);
        Assert.Contains("\"softwareGpu\": true", File.ReadAllText(Path.Combine(Path.GetDirectoryName(g.ExePath)!, "gpuwrap.json")));
    }

    [Fact]
    public void WithoutASoftwareLevelTheCapSaysNotSupported()
    {
        using var env = new TestEnv();
        env.AddGame(777, "Other Unity Game", "OtherUnity");
        var s = env.Service();
        s.Refresh();
        var g = s.Find(777)!;
        Assert.Null(s.ProfileFor(g).SoftwareLevelAbove(0));
        s.Enable(g, 3, byUser: true);
        s.HandleRun(g, SystemCrash());  // 3 -> 2, cap below 3
        var r = s.HandleRun(g, new CrashVerdict(true, false, "crashed (exit code 0xC0000005)", "detail"))!;
        Assert.Contains("still crashes", r.Title);
        Assert.Equal(2, s.State.For(777).Level);
    }

    [Fact]
    public void WholePcCrashOnTheSoftwareLevelIsNotBlamedOnTheGpu()
    {
        var (env, s, g) = Setup(level: 5);
        using var _e = env;
        var r = s.HandleRun(g, SystemCrash())!;
        Assert.Equal(5, s.State.For(TestEnv.Peak).Level);
        Assert.Contains("wasn't using the graphics chip", r.Message);
    }

    [Fact]
    public void WholePcCrashStepsDownEvenWithoutAutoEscalate()
    {
        var (env, s, g) = Setup(level: 2);
        using var _e = env;
        s.State.AutoEscalate = false;
        s.HandleRun(g, SystemCrash());
        Assert.Equal(1, s.State.For(TestEnv.Peak).Level);
    }

    [Fact]
    public void WholePcCrashAtLevelOneSwitchesToSoftware()
    {
        var (env, s, g) = Setup(level: 1);
        using var _e = env;
        var r = s.HandleRun(g, SystemCrash())!;
        Assert.Equal(5, s.State.For(TestEnv.Peak).Level);
        Assert.Contains("drawing on the processor", r.Message);
        Assert.True(s.State.For(TestEnv.Peak).Enabled);
    }

    [Fact]
    public void WholePcCrashAtLevelOneWithoutSoftwareLevelStaysAndSaysSo()
    {
        using var env = new TestEnv();
        env.AddGame(777, "Other Unity Game", "OtherUnity");
        var s = env.Service();
        s.Refresh();
        var g = s.Find(777)!;
        s.Enable(g, 1, byUser: true);
        var r = s.HandleRun(g, SystemCrash())!;
        Assert.Equal(1, s.State.For(777).Level);
        Assert.Contains("gentlest fix", r.Message);
    }

    [Fact]
    public void PeakEndsWithTheSoftwareLevel()
    {
        var p = new ProfileStore(TestEnv.RepoProfilesDir()).For(new GameInfo { AppId = TestEnv.Peak, Name = "PEAK", InstallDir = "" });
        Assert.True(p.Level(p.MaxLevel).IsSoftware);
        Assert.Equal(p.MaxLevel, p.SoftwareLevelAbove(1));
        Assert.All(Enumerable.Range(1, p.MaxLevel - 1), i => Assert.False(p.Level(i).IsSoftware));
    }

    [Fact]
    public void LowestCrashLevelIsKept()
    {
        var (env, s, g) = Setup(level: 4);
        using var _e = env;
        s.HandleRun(g, SystemCrash());   // 4 -> 3
        s.HandleRun(g, SystemCrash());   // 3 -> 2
        var st = s.State.For(TestEnv.Peak);
        Assert.Equal(2, st.Level);
        Assert.Equal(3, st.SystemCrashLevel);
        Assert.Equal(2, st.SystemCrashes);
    }

    [Fact]
    public void GentlerFixGoesOneLevelDown()
    {
        var (env, s, g) = Setup(level: 4);
        using var _e = env;
        Assert.True(s.StepDown(g).Ok);
        Assert.Equal(3, s.State.For(TestEnv.Peak).Level);
        s.Enable(g, 1, byUser: true);
        Assert.True(s.StepDown(g).Ok);
        Assert.Equal(1, s.State.For(TestEnv.Peak).Level);
    }

    [Fact]
    public void DiagnosisExplainsTheRestart()
    {
        var (env, _, g) = Setup();
        using var _e = env;
        var run = new GameRun(g, DateTime.UtcNow.AddMinutes(-8), DateTime.UtcNow.AddMinutes(-4), null);
        var d = Diagnoser.Diagnose(g, run, SystemCrash(), new List<(string, string)>());
        Assert.Equal(FailureKind.SystemCrash, d.Kind);
        Assert.Contains("restarted", d.Title);
    }

    // --------------------------------------------------------------- tracker

    [Fact]
    public void RunTrackerRemembersRunsUntilTheyEnd()
    {
        using var env = new TestEnv();
        var t = new RunTracker(env.Layout);
        Assert.Empty(t.Load());
        t.Started(new TrackedRun(1, 10, DateTime.UtcNow, 2));
        t.Started(new TrackedRun(2, 20, DateTime.UtcNow, 1));
        t.Started(new TrackedRun(1, 10, DateTime.UtcNow, 3));  // same pid again: replaced
        Assert.Equal(2, new RunTracker(env.Layout).Load().Count);
        Assert.Equal(3, t.Load().Single(r => r.Pid == 10).Level);
        t.Ended(10);
        Assert.Equal(20, Assert.Single(t.Load()).Pid);
    }

    [Fact]
    public void DamagedRunningFileIsIgnored()
    {
        using var env = new TestEnv();
        File.WriteAllText(env.Layout.RunningFile, "{ not json");
        Assert.Empty(new RunTracker(env.Layout).Load());
    }
}

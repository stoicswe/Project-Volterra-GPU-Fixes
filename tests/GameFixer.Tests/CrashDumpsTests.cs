using GameFixer.Fixing;
using Xunit;

namespace GameFixer.Tests;

public class CrashDumpsTests
{
    [Fact]
    public void EnableCreatesAMiniDumpKeyAndUndoRemovesIt()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry();
        var d = new CrashDumps(env.Layout, env.System, reg);
        Assert.False(d.IsOn("PEAK.exe"));

        Assert.True(d.Enable(new[] { "PEAK.exe" }).Ok);
        var key = CrashDumps.KeyFor("PEAK.exe");
        Assert.True(d.IsOn("PEAK.exe"));
        Assert.Equal(CrashDumps.DumpTypeMini, reg.Values[(key, "DumpType")]);
        Assert.True(d.AnyOurs);

        Assert.True(d.Undo().Ok);
        Assert.False(reg.KeyExists(key));
        Assert.False(d.AnyOurs);
    }

    [Fact]
    public void KeysThePlayerMadeAreLeftAlone()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry();
        var key = CrashDumps.KeyFor("Game.exe");
        reg.Values[(key, "DumpType")] = 2;  // full dumps, set up by someone else
        var d = new CrashDumps(env.Layout, env.System, reg);

        Assert.True(d.Enable(new[] { "Game.exe" }).Ok);
        Assert.Equal(2, reg.Values[(key, "DumpType")]);
        Assert.False(d.AnyOurs);
        d.Undo();
        Assert.True(reg.KeyExists(key));
    }

    [Fact]
    public void NeedsAdmin()
    {
        using var env = new TestEnv();
        env.System.Admin = false;
        var o = new CrashDumps(env.Layout, env.System, new FakeRegistry()).Enable(new[] { "PEAK.exe" });
        Assert.False(o.Ok);
    }

    [Fact]
    public void SaveTheLogsPicksUpWindowsDumpsAndReports()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var g = s.Find(TestEnv.Peak)!;
        var localAppData = Path.GetDirectoryName(env.Layout.DataDir)!;
        var dumps = Path.Combine(localAppData, "CrashDumps");
        Directory.CreateDirectory(dumps);
        File.WriteAllText(Path.Combine(dumps, "PEAK.exe.2892.dmp"), "MDMP");
        File.WriteAllText(Path.Combine(dumps, "Other.exe.1.dmp"), "MDMP");
        var wer = Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive", "AppHang_PEAK.exe_abc_123");
        Directory.CreateDirectory(wer);
        File.WriteAllText(Path.Combine(wer, "Report.wer"), "EventType=AppHangB1");
        var locallow = Path.Combine(env.Detector().UnityLogDir(g.UnityCompany!, g.UnityProduct!), "Crashes", "Crash_1");
        Directory.CreateDirectory(locallow);
        File.WriteAllText(Path.Combine(locallow, "error.log"), "crash");

        var run = new GameRun(g, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow, 1);
        var files = EvidenceFiles.For(env.Layout, env.Detector(), env.TempDir, run).Select(f => f.Source).ToList();
        Assert.Contains("windows-dumps/PEAK.exe.2892.dmp", files);
        Assert.DoesNotContain("windows-dumps/Other.exe.1.dmp", files);
        Assert.Contains("windows-reports/AppHang_PEAK.exe_abc_123/Report.wer", files);
        Assert.Contains("unity-crash/Crash_1/error.log", files);
    }
}

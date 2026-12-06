using System.IO.Compression;
using GameFixer.Fixing;
using Xunit;

namespace GameFixer.Tests;

public class ReportBuilderTests
{
    [Fact]
    public void ReportHasSummaryStateLogsAndGameLogs()
    {
        using var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var g = s.Find(TestEnv.Peak)!;
        s.Enable(g, 1, byUser: true);
        var det = env.Detector();
        var wdir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(wdir);
        File.WriteAllText(Path.Combine(wdir, "gpuwrap.log"), "D3D12CreateDevice -> 0x00000000 S_OK\n");
        var udir = det.UnityLogDir(g.UnityCompany!, g.UnityProduct!);
        Directory.CreateDirectory(udir);
        File.WriteAllText(Path.Combine(udir, "Player.log"), "player log");

        var zip = ReportBuilder.Build(s, env.Layout, new SystemTweaks(env.Layout, env.System, new FakeRegistry()), det,
                                      env.System, Path.Combine(env.Root, "out"), new DateTime(2026, 12, 6, 10, 0, 0));
        Assert.EndsWith("GameFixer-report-2026-12-06-100000.zip", zip);
        using var z = ZipFile.OpenRead(zip);
        var names = z.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("summary.txt", names);
        Assert.Contains("state.json", names);
        Assert.Contains("wrapper-logs/" + Path.GetFileNameWithoutExtension(g.ExePath!) + "/gpuwrap.log", names);
        Assert.Contains($"games/{TestEnv.Peak}/Player.log", names);
        using var r = new StreamReader(z.GetEntry("summary.txt")!.Open());
        var summary = r.ReadToEnd();
        Assert.Contains("PEAK (app 3527290)", summary);
        Assert.Contains("GPU timeout settings applied: False", summary);
    }

    [Fact]
    public void ReportStillSavesWhenEventLogFailsAndNothingExists()
    {
        using var env = new TestEnv();
        env.System.GpuResetThrows = true;
        env.System.SteamDir = null;
        var s = env.Service();
        s.Refresh();
        var zip = ReportBuilder.Build(s, env.Layout, new SystemTweaks(env.Layout, env.System, new FakeRegistry()),
                                      env.Detector(), env.System, Path.Combine(env.Root, "out"));
        using var z = ZipFile.OpenRead(zip);
        using var r = new StreamReader(z.GetEntry("summary.txt")!.Open());
        var summary = r.ReadToEnd();
        Assert.Contains("Steam: not found", summary);
        Assert.Contains("unknown (event log unavailable", summary);
    }
}

using System.IO.Compression;
using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

/// <summary>The failed-game log tool: diagnosis rules and the per-game zip.</summary>
public class FailureLogTests
{
    private sealed class Ctx : IDisposable
    {
        public TestEnv Env = new();
        public GameFixService Service;
        public GameInfo Game;
        public FailureLog Log;
        public string WrapperDir;
        public string UnityDir;

        public Ctx()
        {
            Env.AddPeak();
            Service = Env.Service();
            Service.Refresh();
            Game = Service.Find(TestEnv.Peak)!;
            Log = new FailureLog(Env.Layout, Env.Detector(), Env.TempDir, Service);
            WrapperDir = Env.Layout.WrapperLogDirFor(Game.ExePath!);
            Directory.CreateDirectory(WrapperDir);
            UnityDir = Env.Detector().UnityLogDir(Game.UnityCompany!, Game.UnityProduct!);
            Directory.CreateDirectory(UnityDir);
        }

        public GameRun Run(int? exit, double seconds = 600) => new(Game, DateTime.UtcNow.AddSeconds(-seconds), DateTime.UtcNow, exit);
        public Diagnosis? Check(GameRun run) => Log.Check(run, Env.Detector().Evaluate(run));
        public void Dispose() => Env.Dispose();
    }

    private static int Code(uint c) => unchecked((int)c);

    [Fact]
    public void NormalRunIsNotReported()
    {
        using var c = new Ctx();
        Assert.Null(c.Check(c.Run(0)));
        Assert.Null(c.Service.State.For(TestEnv.Peak).LastFailure);
    }

    [Fact]
    public void GpuHangIsExplainedWithTheTimeoutAdvice()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "device-removed.marker"), "api=d3d12\nreason=0x887A0006\n");
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "12:00:00 D3D12CreateDevice(minFL=0xB000, probe=0) -> 0x00000000 S_OK\n" +
            "12:05:00 DEVICE REMOVED: reason 0x887A0006 DXGI_ERROR_DEVICE_HUNG: the GPU took too long\n" +
            "12:05:00 DRED: last ops on queue 0: Draw, Draw, Dispatch\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Equal(FailureKind.GpuHung, d.Kind);
        Assert.Contains("limits the frame rate", d.WhatToTry);
        Assert.Contains(d.Evidence, e => e.Source == "wrapper/d3d12.log" && e.Line.Contains("DEVICE REMOVED"));
        Assert.Contains(d.Evidence, e => e.Line.StartsWith("12:05:00 DRED") || e.Line.Contains("DRED:"));
        Assert.Equal(FailureKind.GpuHung, c.Service.State.For(TestEnv.Peak).LastFailure!.Kind);
    }

    [Fact]
    public void PageFaultIsAGpuFault()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "13:48:44.650 [ 8944] DEVICE REMOVED: reason 0x887A0005 DXGI_ERROR_DEVICE_REMOVED: x\n" +
            "13:48:44.651 [ 8944] DRED: GPU page fault at VA 0x0000000012340000\n");
        Assert.Equal(FailureKind.GpuFault, c.Check(c.Run(Code(0x887A0005)))!.Kind);
    }

    [Fact]
    public void WindowsResetEventIsADriverError()
    {
        using var c = new Ctx();
        c.Env.System.GpuReset = true;
        Assert.Equal(FailureKind.DriverError, c.Check(c.Run(0))!.Kind);
    }

    [Fact]
    public void CrashInQualcommDriverIsNamed()
    {
        using var c = new Ctx();
        var run = c.Run(Code(0xC0000005));
        var crashDir = Path.Combine(c.Env.TempDir, c.Game.UnityCompany!, c.Game.UnityProduct!, "Crashes", "Crash_1");
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(Path.Combine(crashDir, "error.log"),
            "PEAK.exe caused an Access Violation (0xc0000005)\n  in module qcdx11arm64xum.dll at 0033:7ff8a1b2c3d4.\n");
        File.WriteAllBytes(Path.Combine(crashDir, "crash.dmp"), new byte[1024]);
        var d = c.Check(run)!;
        Assert.Equal(FailureKind.DriverCrash, d.Kind);
        Assert.Contains("Qualcomm graphics driver", d.WhatHappened);
        Assert.Contains(d.Evidence, e => e.Source.StartsWith("unity-crash/Crash_1/error.log") && e.Line.Contains("qcdx11arm64xum.dll"));
    }

    [Fact]
    public void GraphicsSetupFailureFromPlayerLog()
    {
        using var c = new Ctx();
        var run = c.Run(1, seconds: 5);
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), "Initialize engine\nFailed to create D3D12 device\nNo supported renderers found, exiting\n");
        var d = c.Check(run)!;
        Assert.Equal(FailureKind.GraphicsStartFailed, d.Kind);
    }

    [Fact]
    public void GraphicsSetupFailureFromWrapperLog()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "D3D12CreateDevice(minFL=0xC000, probe=0) -> 0x887A0004 DXGI_ERROR_UNSUPPORTED\n");
        Assert.Equal(FailureKind.GraphicsStartFailed, c.Check(c.Run(1, seconds: 4))!.Kind);
    }

    [Fact]
    public void SuccessfulDeviceCreationIsNotAFailure()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "D3D12CreateDevice(minFL=0xB000, probe=0) -> 0x00000000 S_OK\n");
        Assert.Equal(FailureKind.GameCrash, c.Check(c.Run(Code(0xC0000005)))!.Kind);
    }

    [Fact]
    public void OutOfMemoryIsExplained()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), "Could not allocate memory: System out of memory!\nCrash!!!\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Equal(FailureKind.OutOfMemory, d.Kind);
        Assert.Contains("Close other programs", d.WhatToTry);
    }

    [Fact]
    public void MissingDebugLayerAloneIsNotBlamed()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "D3D12GetDebugInterface -> 0x887A002D DXGI_ERROR_SDK_COMPONENT_MISSING\n");
        Assert.NotEqual(FailureKind.MissingComponent, c.Check(c.Run(Code(0xC0000005)))!.Kind);
    }

    [Fact]
    public void QuickErrorExitIsFailedToStart()
    {
        using var c = new Ctx();
        var d = c.Check(c.Run(3, seconds: 4))!;
        Assert.Equal(FailureKind.FailedToStart, d.Kind);
        Assert.Contains("right after starting", d.Title);
    }

    [Fact]
    public void QuickCleanExitIsNotAFailure()
    {
        using var c = new Ctx();
        Assert.Null(c.Check(c.Run(0, seconds: 3)));   // launchers hand over and exit with 0
    }

    [Fact]
    public void WrapperBlockingStartIsExplained()
    {
        using var c = new Ctx();
        Assert.True(c.Service.Enable(c.Game, 1, byUser: true).Ok);
        var d = c.Check(c.Run(Code(0xC0000135), seconds: 1))!;
        Assert.Equal(FailureKind.WrapperBlockedStart, d.Kind);
        Assert.Contains("turned off", d.WhatToTry);
    }

    [Fact]
    public void CaughtDriverCrashIsReportedEvenAfterANormalExit()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "CAUGHT hardware fault 0xC0000005 in D3D12EnableExperimentalFeatures\n");
        File.WriteAllText(Path.Combine(c.WrapperDir, "wrapper-caught.marker"), "call=D3D12EnableExperimentalFeatures\ncritical=0\n");
        var d = c.Check(c.Run(0))!;
        Assert.Equal(FailureKind.DriverCrashCaught, d.Kind);
    }

    [Fact]
    public void OldCaughtMarkerIsIgnored()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "CAUGHT hardware fault 0xC0000005 in X\n");
        var marker = Path.Combine(c.WrapperDir, "wrapper-caught.marker");
        File.WriteAllText(marker, "critical=0\n");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-2));
        Assert.Null(c.Check(c.Run(0)));
    }

    [Fact]
    public void SaveLogsZipsOnlyThisGamesFilesWithAReadme()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"), "DEVICE REMOVED: reason 0x887A0006 DXGI_ERROR_DEVICE_HUNG: x\n");
        File.WriteAllText(Path.Combine(c.WrapperDir, "device-removed.marker"), "api=d3d12\nreason=0x887A0006\n");
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), "player log");
        var other = c.Env.Layout.WrapperLogDirFor("/x/OtherGame.exe");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "d3d12.log"), "someone else's log");
        c.Check(c.Run(Code(0x887A0006)));

        var o = c.Log.SaveLogs(c.Game, Path.Combine(c.Env.Root, "Desktop"), out var zip);
        Assert.True(o.Ok, o.UserSummary);
        Assert.NotNull(zip);
        Assert.StartsWith("GameFixer-PEAK-", Path.GetFileName(zip));
        using var z = ZipFile.OpenRead(zip!);
        var names = z.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("README.txt", names);
        Assert.Contains("system.txt", names);
        Assert.Contains("wrapper/d3d12.log", names);
        Assert.Contains("wrapper/device-removed.marker", names);
        Assert.Contains("unity/Player.log", names);
        Assert.DoesNotContain(names, n => n.Contains("OtherGame"));
        using var r = new StreamReader(z.GetEntry("README.txt")!.Open());
        var readme = r.ReadToEnd();
        Assert.Contains("stopped responding", readme);
        Assert.Contains("What to try:", readme);
        Assert.Contains("[wrapper/d3d12.log] DEVICE REMOVED", readme);
    }

    [Fact]
    public void SaveLogsWithoutARecordedFailureStillWorks()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), "player log");
        var o = c.Log.SaveLogs(c.Game, Path.Combine(c.Env.Root, "Desktop"), out var zip);
        Assert.True(o.Ok, o.UserSummary);
        using var z = ZipFile.OpenRead(zip!);
        Assert.NotNull(z.GetEntry("unity/Player.log"));
    }

    [Fact]
    public void OversizedDumpIsLeftOutAndListed()
    {
        using var c = new Ctx();
        var run = c.Run(Code(0xC0000005));
        var crashDir = Path.Combine(c.Env.TempDir, c.Game.UnityCompany!, c.Game.UnityProduct!, "Crashes", "Crash_9");
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(Path.Combine(crashDir, "error.log"), "crash");
        using (var fs = File.Create(Path.Combine(crashDir, "crash.dmp"))) fs.SetLength(GameLogBundle.MaxTotalBytes + 1);
        c.Check(run);
        Assert.True(c.Log.SaveLogs(c.Game, Path.Combine(c.Env.Root, "Desktop"), out var zip).Ok);
        using var z = ZipFile.OpenRead(zip!);
        Assert.NotNull(z.GetEntry("unity-crash/Crash_9/error.log"));
        Assert.Null(z.GetEntry("unity-crash/Crash_9/crash.dmp"));
        using var r = new StreamReader(z.GetEntry("README.txt")!.Open());
        Assert.Contains("over the 100 MB limit", r.ReadToEnd());
    }

    [Fact]
    public void UnwritableOutputFolderIsAPlainFailure()
    {
        using var c = new Ctx();
        var blocker = Path.Combine(c.Env.Root, "notafolder");
        File.WriteAllText(blocker, "x");   // a file where the folder should be
        var o = c.Log.SaveLogs(c.Game, blocker, out var zip);
        Assert.False(o.Ok);
        Assert.True(o.Has(Problem.ReportFailed));
        Assert.Null(zip);
    }

    // Error text from the field reports in the failing-games research (Dec 2026).
    [Theory]
    [InlineData("OpenGL 3.2 is required but your version is 0.0", FailureKind.OpenGLMissing)]
    [InlineData("Error: This game requires OpenGL 3.3 or newer", FailureKind.OpenGLMissing)]
    [InlineData("Your GPU is not supported. Please check the system requirements.", FailureKind.GpuNotSupported)]
    [InlineData("Once Human: unsupported graphics unit", FailureKind.GpuNotSupported)]
    [InlineData("EasyAntiCheat: Game is incompatible with ARM64", FailureKind.AntiCheatBlocked)]
    [InlineData("Failed to present D3D11 swapchain due to device reset/removed.", FailureKind.DriverError)]
    [InlineData("Crash!!!\n  0x00007FF8 (qcdx12arm64xum8280) OpenAdapter12", FailureKind.DriverCrash)]
    public void FieldReportErrorTextIsRecognized(string playerLog, FailureKind expected)
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), playerLog.Replace("\\n", "\n") + "\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Equal(expected, d.Kind);
    }

    [Fact]
    public void DevKitD3D12DriverDllIsADriverCrash()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.UnityDir, "Player.log"), "Crash!!!\n0x00007FF8A1B2C3D4 (qcdx12arm64xum8280.dll) OpenAdapter12\n");
        Assert.Equal(FailureKind.DriverCrash, c.Check(c.Run(Code(0xC0000005)))!.Kind);
    }

    [Fact]
    public void IllegalInstructionPointsToWindowsUpdate()
    {
        using var c = new Ctx();
        var d = c.Check(c.Run(Code(0xC000001D)))!;
        Assert.Equal(FailureKind.CpuInstruction, d.Kind);
        Assert.Contains("Windows Update", d.WhatToTry);
    }

    [Fact]
    public void RejectedShaderBeforeACrashIsExplained()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "[12:00:01.100] D3D12CreateDevice(minFL=0xB000, probe=0) -> 0x00000000 S_OK\n"
            + "[12:00:03.250] PIPELINE REJECTED: graphics -> 0x80070057 E_INVALIDARG: an argument was not valid. VS=1204B PS=3380B "
            + "DS=0B HS=0B GS=0B inputs=3 targets=1 [28] depth=45 samples=1/0 topology=3 rootSig=set streamOut=0\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Equal(FailureKind.ShaderRejected, d.Kind);
        Assert.Contains(d.Evidence, e => e.Source.Contains("d3d12.log") && e.Line.Contains("PIPELINE REJECTED"));
    }

    [Fact]
    public void RejectedShaderWithoutACrashIsNotReported()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "[12:00:03.250] PIPELINE REJECTED: compute -> 0x80070057 E_INVALIDARG: an argument was not valid. CS=88B rootSig=set\n");
        Assert.Null(c.Check(c.Run(0, seconds: 600)));
    }

    [Fact]
    public void FailedFeatureCheckIsKeptAsEvidence()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "[12:00:01.000] CheckFeatureSupport(feature 27, 8 bytes) -> 0x80070057 E_INVALIDARG (the game may treat this GPU as unsupported)\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Contains(d.Evidence, e => e.Line.Contains("feature 27"));
    }

    [Fact]
    public void ResetGuardStopIsExplainedAsProtectingWindows()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "reset-guard.marker"), "resets=2\r\nlimit=2\r\nrefused=D3D12CreateDevice\r\nretryAfterSeconds=41\r\n");
        File.WriteAllText(Path.Combine(c.WrapperDir, "d3d12.log"),
            "[12:00:09.000] RESET GUARD: 2 GPU resets in the last 60 s (limit 2). Refused D3D12CreateDevice so Windows doesn't crash\n");
        var d = c.Check(c.Run(1))!;
        Assert.Equal(FailureKind.ResetGuardStopped, d.Kind);
        Assert.Contains("Windows", d.WhatHappened);
        Assert.Contains(d.Evidence, e => e.Line.Contains("RESET GUARD"));
    }

    [Fact]
    public void CriticalMemoryBeforeACrashIsOutOfMemory()
    {
        using var c = new Ctx();
        File.WriteAllText(Path.Combine(c.WrapperDir, "dxgi.log"),
            "[12:10:00.000] MEMORY CRITICAL: the game uses 5980 MB of its 6400 MB video memory budget (93%); stalls, GPU resets or an out-of-memory crash may follow\n");
        var d = c.Check(c.Run(Code(0xC0000005)))!;
        Assert.Equal(FailureKind.OutOfMemory, d.Kind);
        Assert.Contains(d.Evidence, e => e.Line.Contains("MEMORY CRITICAL"));
    }

    [Fact]
    public void FailureRecordSurvivesARestart()
    {
        using var c = new Ctx();
        c.Check(c.Run(3, seconds: 2));
        var again = c.Env.Service();
        Assert.Equal(FailureKind.FailedToStart, again.State.For(TestEnv.Peak).LastFailure!.Kind);
    }
}

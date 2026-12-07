using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

/// <summary>Every signal the watcher uses to decide "that was a crash", plus the
/// cases that must NOT count as a crash (normal quits, stale files).</summary>
public class CrashDetectorTests
{
    private static (TestEnv env, GameInfo game) Setup(bool wrapped = true)
    {
        var env = new TestEnv();
        env.AddPeak();
        var s = env.Service();
        s.Refresh();
        var g = s.Find(TestEnv.Peak)!;
        // PEAK has its own profile, so Refresh switches it on automatically.
        if (wrapped) Assert.True(s.Enable(g, 1, byUser: true).Ok);
        else Assert.True(s.Disable(g, byUser: true).Ok);
        return (env, g);
    }

    private static GameRun Run(GameInfo g, int? exit, double seconds = 600) =>
        new(g, DateTime.UtcNow.AddSeconds(-seconds), DateTime.UtcNow, exit);

    private static int Code(uint c) => unchecked((int)c);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]   // 0xFFFFFFFF: "quit with error", not a crash
    public void NormalExitsAreNotCrashes(int exit)
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, exit));
        Assert.False(v.Crashed, v.Detail);
        Assert.False(v.WrapperSuspect);
        Assert.Equal("normal exit", v.Reason);
    }

    [Fact]
    public void UnknownExitCodeWithNoOtherSignalIsNormal()
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, null));
        Assert.False(v.Crashed);
        Assert.Contains("exit code unknown", v.Detail);
    }

    [Theory]
    [InlineData(0xC0000135u, "STATUS_DLL_NOT_FOUND")]
    [InlineData(0xC0000139u, "STATUS_ENTRYPOINT_NOT_FOUND")]
    [InlineData(0xC0000142u, "STATUS_DLL_INIT_FAILED")]
    [InlineData(0xC000007Bu, "STATUS_INVALID_IMAGE_FORMAT")]
    public void LoaderFailureWithOurDllsBlamesTheWrapper(uint code, string name)
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, Code(code), seconds: 2));
        Assert.True(v.Crashed);
        Assert.True(v.WrapperSuspect, "loader failure with our DLLs present must turn the wrapper off, not escalate");
        Assert.Contains(name, v.Reason);
    }

    [Fact]
    public void LoaderFailureWithoutOurDllsIsNotOurFault()
    {
        var (env, g) = Setup(wrapped: false);
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, Code(0xC0000135), seconds: 2));
        Assert.True(v.Crashed);
        Assert.False(v.WrapperSuspect);
    }

    [Theory]
    [InlineData(0xC0000005u, "access violation")]
    [InlineData(0xC0000409u, "fail-fast")]
    [InlineData(0xC00000FDu, "stack overflow")]
    [InlineData(0xC0000374u, "heap corruption")]
    [InlineData(0xE06D7363u, "C++ exception")]
    [InlineData(0x887A0005u, "device removed")]
    [InlineData(0x887A0006u, "device hung")]
    public void KnownCrashCodesAreNamed(uint code, string words)
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, Code(code)));
        Assert.True(v.Crashed);
        Assert.False(v.WrapperSuspect);
        Assert.Contains(words, v.Reason);
        Assert.Contains($"0x{code:X8}", v.Reason);
    }

    [Fact]
    public void UnlistedErrorCodeStillCountsAsCrash()
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, Code(0xC0001234)));
        Assert.True(v.Crashed);
        Assert.Contains("0xC0001234", v.Reason);
    }

    [Fact]
    public void DeviceRemovedMarkerIsReadInPlainWords()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "device-removed.marker"), "api=d3d12\nreason=0x887A0006\n");

        var v = env.Detector().Evaluate(Run(g, 0));
        Assert.True(v.Crashed, "a GPU reset counts even if the game exited cleanly afterwards");
        Assert.Contains("DirectX 12", v.Reason);
        Assert.Contains("DXGI_ERROR_DEVICE_HUNG", v.Reason);
    }

    [Fact]
    public void ResetGuardMarkerWinsOverTheDeviceRemovedMarker()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "device-removed.marker"), "api=d3d12\nreason=0x887A0006\n");
        File.WriteAllText(Path.Combine(dir, "reset-guard.marker"), "resets=2\r\nlimit=2\r\nrefused=D3D12CreateDevice\r\nretryAfterSeconds=41\r\n");

        var v = env.Detector().Evaluate(Run(g, 0));
        Assert.True(v.Crashed);
        Assert.StartsWith(CrashDetector.ResetGuardReason, v.Reason);
        Assert.Contains("D3D12CreateDevice", v.Reason);
    }

    [Fact]
    public void OldResetGuardMarkerIsIgnored()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "reset-guard.marker");
        File.WriteAllText(marker, "resets=2\nlimit=2\n");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddHours(-1));
        Assert.False(env.Detector().Evaluate(Run(g, 0)).Crashed);
    }

    [Fact]
    public void MarkerFromAnEarlierRunIsIgnored()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "device-removed.marker");
        File.WriteAllText(marker, "api=d3d11\nreason=0x887A0005\n");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddHours(-3));

        Assert.False(env.Detector().Evaluate(Run(g, 0)).Crashed);
    }

    [Theory]
    [InlineData("", "unknown API, unknown reason")]
    [InlineData("garbage without equals\n", "unknown API, unknown reason")]
    [InlineData("api=d3d11\nreason=0x12345678\n", "DirectX 11, 0x12345678")]
    [InlineData("api=vulkan\nreason=0x887a0007\n", "vulkan, DXGI_ERROR_DEVICE_RESET (GPU fault)")]
    [InlineData("api=d3d12\napi=d3d11\nreason=0x887A0005\n", "DirectX 11, DXGI_ERROR_DEVICE_REMOVED")]
    public void MarkerParsingNeverThrows(string content, string expected)
    {
        using var env = new TestEnv();
        var f = Path.Combine(env.Root, "m.marker");
        File.WriteAllText(f, content);
        Assert.Equal(expected, CrashDetector.ParseMarker(f));
    }

    [Fact]
    public void WrapperFatalPlusEarlyCrashBlamesTheWrapper()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "gpuwrap.log"), "info: start\nFATAL: could not load the real d3d12.dll (error 126)\n");

        var v = env.Detector().Evaluate(Run(g, Code(0xC0000005), seconds: 3));
        Assert.True(v.Crashed);
        Assert.True(v.WrapperSuspect);
        Assert.Contains("FATAL: could not load", v.Detail);
    }

    [Fact]
    public void WrapperFatalButLongRunIsNotBlamedOnTheWrapper()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "gpuwrap.log"), "FATAL: something\n");

        var v = env.Detector().Evaluate(Run(g, Code(0xC0000005), seconds: 900));
        Assert.True(v.Crashed);
        Assert.False(v.WrapperSuspect);
    }

    [Fact]
    public void PreviousLogFatalIsIgnored()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "gpuwrap.previous.log"), "FATAL: old run\n");

        var v = env.Detector().Evaluate(Run(g, Code(0xC0000005), seconds: 3));
        Assert.False(v.WrapperSuspect);
    }

    [Fact]
    public void UnityCrashFolderIsACrash()
    {
        var (env, g) = Setup();
        using var _ = env;
        Assert.NotNull(g.UnityCompany);
        var run = Run(g, 0);
        Directory.CreateDirectory(Path.Combine(env.TempDir, g.UnityCompany!, g.UnityProduct!, "Crashes", "Crash_2026-12-06"));

        var v = env.Detector().Evaluate(run);
        Assert.True(v.Crashed);
        Assert.Equal("Unity crash report", v.Reason);
    }

    [Fact]
    public void UnityPlayerLogCrashIsACrash()
    {
        var (env, g) = Setup();
        using var _ = env;
        var run = Run(g, 0);
        var dir = env.Detector().UnityLogDir(g.UnityCompany!, g.UnityProduct!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Player.log"), "Loading...\n========== OUTPUTTING STACK TRACE ==================\nCrash!!!\n");

        var v = env.Detector().Evaluate(run);
        Assert.True(v.Crashed);
        Assert.Contains("Player.log", v.Reason);
    }

    [Fact]
    public void OldPlayerLogIsIgnored()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Detector().UnityLogDir(g.UnityCompany!, g.UnityProduct!);
        Directory.CreateDirectory(dir);
        var log = Path.Combine(dir, "Player.log");
        File.WriteAllText(log, "Crash!!!\n");
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddDays(-1));

        Assert.False(env.Detector().Evaluate(Run(g, 0)).Crashed);
    }

    [Fact]
    public void WindowsGpuResetEventIsACrash()
    {
        var (env, g) = Setup();
        using var _ = env;
        env.System.GpuReset = true;
        var v = env.Detector().Evaluate(Run(g, 0));
        Assert.True(v.Crashed);
        Assert.Contains("4101", v.Reason);
    }

    [Fact]
    public void UnreadableEventLogIsLoggedNotThrown()
    {
        var (env, g) = Setup();
        using var _ = env;
        using var log = new LogCapture();
        env.System.GpuResetThrows = true;

        var v = env.Detector().Evaluate(Run(g, 0));
        Assert.False(v.Crashed);
        Assert.Contains("event log unreadable", v.Detail);
        Assert.True(log.Has(LogLevel.Warn, "GPU resets won't be detected"), log.Dump());
    }

    [Fact]
    public void GameWithoutExeStillEvaluates()
    {
        using var env = new TestEnv();
        var g = new GameInfo { AppId = 1, Name = "Ghost", InstallDir = env.Root };
        var v = env.Detector().Evaluate(new GameRun(g, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, Code(0xC0000135)));
        Assert.True(v.Crashed);
        Assert.False(v.WrapperSuspect);
    }

    private static string WritePlayerLog(TestEnv env, GameInfo g, string text)
    {
        var dir = env.Detector().UnityLogDir(g.UnityCompany!, g.UnityProduct!);
        Directory.CreateDirectory(dir);
        var log = Path.Combine(dir, "Player.log");
        File.WriteAllText(log, text);
        return log;
    }

    // From a real PEAK report: the game ran 3.5 s with our DLLs, exit code
    // unknown, and Player.log was still the one from the run before.
    [Fact]
    public void UnityGameThatNeverWroteItsLogBlamesTheWrapper()
    {
        var (env, g) = Setup();
        using var _ = env;
        var log = WritePlayerLog(env, g, "old run\n");
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddHours(-1));

        var v = env.Detector().Evaluate(Run(g, null, seconds: 3.5));
        Assert.True(v.Crashed, v.Detail);
        Assert.True(v.WrapperSuspect, "a game that never got to its log with our DLLs present must turn the wrapper off");
        Assert.Contains("before it wrote its log", v.Reason);
    }

    [Fact]
    public void QuickExitWithoutOurDllsIsNotBlamedOnUs()
    {
        var (env, g) = Setup(wrapped: false);
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, null, seconds: 3.5));
        Assert.False(v.WrapperSuspect, v.Detail);
    }

    [Fact]
    public void QuickExitAfterUnityStartedIsNotBlamedOnUs()
    {
        var (env, g) = Setup();
        using var _ = env;
        WritePlayerLog(env, g, "Initialize engine version: 6000.3.15f1\n");
        var v = env.Detector().Evaluate(Run(g, null, seconds: 3.5));
        Assert.False(v.WrapperSuspect, v.Detail);
    }

    [Fact]
    public void QuickExitWithCodeZeroIsALauncherHandingOver()
    {
        var (env, g) = Setup();
        using var _ = env;
        var v = env.Detector().Evaluate(Run(g, 0, seconds: 3.5));
        Assert.False(v.Crashed, v.Detail);
    }

    [Fact]
    public void QuickExitIsNotBlamedOnUsWhenTheWrapperLogged()
    {
        var (env, g) = Setup();
        using var _ = env;
        var dir = env.Layout.WrapperLogDirFor(g.ExePath!);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "d3d11.log"), "D3D11CreateDevice -> 0x00000000 S_OK\n");
        var v = env.Detector().Evaluate(Run(g, null, seconds: 3.5));
        Assert.False(v.WrapperSuspect, v.Detail);
    }

    // Also from that report: Player.log stopped right after a graphics setting changed.
    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void PlayerLogEndingMidGameIsAFreeze(int? exit)
    {
        var (env, g) = Setup();
        using var _ = env;
        WritePlayerLog(env, g, "Transitioning to SettingsPage\nRenderScaleSetting changed\nShadowDistanceSettings changed\n");
        var v = env.Detector().Evaluate(Run(g, exit, seconds: 300));
        Assert.True(v.Crashed, v.Detail);
        Assert.False(v.WrapperSuspect);
        Assert.Contains("may have frozen", v.Reason);
        Assert.Contains("ShadowDistanceSettings changed", v.Reason);
    }

    [Theory]
    [InlineData("Input System module state changed to: ShutdownInProgress.\n")]
    [InlineData("Cleanup mono\n")]
    public void PlayerLogWithShutdownLinesIsNotAFreeze(string ending)
    {
        var (env, g) = Setup();
        using var _ = env;
        WritePlayerLog(env, g, "ShadowDistanceSettings changed\n" + ending);
        Assert.False(env.Detector().Evaluate(Run(g, 1, seconds: 300)).Crashed);
    }

    [Fact]
    public void ExitCodeZeroIsNeverAFreeze()
    {
        var (env, g) = Setup();
        using var _ = env;
        WritePlayerLog(env, g, "ShadowDistanceSettings changed\n");
        Assert.False(env.Detector().Evaluate(Run(g, 0, seconds: 300)).Crashed);
    }
}

using GameFixer.Fixing;
using Xunit;

namespace GameFixer.Tests;

public class GameInspectorTests
{
    private static GameInfo Inspect(TestEnv env, string dir, int id = 1)
    {
        var g = new GameInfo { AppId = id, Name = "Game", InstallDir = dir };
        GameInspector.Inspect(g, env.System);
        return g;
    }

    [Fact]
    public void DetectsUnityX64Game()
    {
        using var env = new TestEnv();
        var g = Inspect(env, env.AddPeak());
        Assert.EndsWith("PEAK.exe", g.ExePath);
        Assert.True(g.IsUnity);
        Assert.True(g.IsX64);
        Assert.Equal("Studio", g.UnityCompany);
        Assert.Equal("PEAK", g.UnityProduct);
        Assert.Null(g.AntiCheat);
        Assert.Null(g.ForeignProxy);
    }

    [Theory]
    [InlineData(GameInspector.MachineArm64)]
    [InlineData(GameInspector.MachineX86)]
    public void NonX64GamesAreFlagged(ushort machine)
    {
        using var env = new TestEnv();
        var g = Inspect(env, env.AddGame(2, "Native", "Native", machine: machine));
        Assert.False(g.IsX64);
        Assert.Equal(machine, g.ExeMachine);
    }

    [Fact]
    public void TruncatedOrBogusExeGivesMachineZero()
    {
        using var env = new TestEnv();
        var f = Path.Combine(env.Root, "bad.exe");
        File.WriteAllBytes(f, new byte[] { (byte)'M', (byte)'Z', 1, 2 });
        Assert.Equal(0, GameInspector.PeMachine(f));
        var pe = TestEnv.FakeExe(GameInspector.MachineX64);
        BitConverter.GetBytes(0x7FFFFFF0).CopyTo(pe, 0x3C);  // header offset past the end
        File.WriteAllBytes(f, pe);
        Assert.Equal(0, GameInspector.PeMachine(f));
        Assert.Equal(0, GameInspector.PeMachine(Path.Combine(env.Root, "missing.exe")));
    }

    [Fact]
    public void AntiCheatIsDetected()
    {
        using var env = new TestEnv();
        Assert.Equal("EasyAntiCheat", Inspect(env, env.AddGame(3, "Shooter", "Shooter", antiCheat: "EasyAntiCheat")).AntiCheat);
    }

    [Fact]
    public void OtherModsDllsAreNotOurs()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        File.WriteAllText(Path.Combine(dir, "dxgi.dll"), "ReShade");
        Assert.EndsWith("dxgi.dll", Inspect(env, dir).ForeignProxy);
        File.WriteAllText(Path.Combine(dir, "dxgi.dll"), FakeSystem.WrapperSignature);
        Assert.Null(Inspect(env, dir).ForeignProxy);
    }

    [Fact]
    public void NonUnityGamePicksBiggestExe()
    {
        using var env = new TestEnv();
        var dir = env.AddGame(4, "Big", "Big", unity: false);
        File.WriteAllBytes(Path.Combine(dir, "launcher.exe"), new byte[10]);
        File.WriteAllBytes(Path.Combine(dir, "unins000.exe"), new byte[100000]);
        var g = Inspect(env, dir);
        Assert.EndsWith("Big.exe", g.ExePath);
        Assert.False(g.IsUnity);
    }

    [Fact]
    public void EmptyOrMissingFolderHasNoExe()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        var empty = Path.Combine(env.Root, "empty");
        Directory.CreateDirectory(empty);
        Assert.Null(Inspect(env, empty).ExePath);
        Assert.Null(Inspect(env, Path.Combine(env.Root, "nope")).ExePath);
        Assert.True(log.Has("no game exe found"), log.Dump());
    }

    [Fact]
    public void BadAppInfoIsIgnored()
    {
        using var env = new TestEnv();
        var dir = env.AddPeak();
        File.WriteAllText(Path.Combine(dir, "PEAK_Data", "app.info"), "OnlyOneLine");
        var g = Inspect(env, dir);
        Assert.True(g.IsUnity);
        Assert.Null(g.UnityCompany);
    }

    [Fact]
    public void ConfigIsOursOnlyWithMarker()
    {
        using var env = new TestEnv();
        var f = Path.Combine(env.Root, "gpuwrap.json");
        File.WriteAllText(f, "{ \"writtenBy\": \"Game Fixer\" }");
        Assert.True(GameInspector.IsOurFile(f, env.System));
        File.WriteAllText(f, "{ \"something\": 1 }");
        Assert.False(GameInspector.IsOurFile(f, env.System));
    }

    // Unreal games (e.g. It Takes Two) keep the real exe in <Project>\Binaries\Win64.
    [Fact]
    public void FindsTheUnrealShippingExe()
    {
        using var env = new TestEnv();
        var dir = Path.Combine(env.Root, "UnrealGame");
        var win64 = Path.Combine(dir, "Nuts", "Binaries", "Win64");
        var engine = Path.Combine(dir, "Engine", "Binaries", "Win64");
        Directory.CreateDirectory(win64);
        Directory.CreateDirectory(engine);
        File.WriteAllBytes(Path.Combine(dir, "UnrealGame.exe"), TestEnv.FakeExe(GameInspector.MachineX64));
        File.WriteAllBytes(Path.Combine(win64, "UnrealGame-Win64-Shipping.exe"), TestEnv.FakeExe(GameInspector.MachineX64));
        File.WriteAllBytes(Path.Combine(win64, "CrashReportClient.exe"), new byte[100_000]);
        File.WriteAllBytes(Path.Combine(engine, "Tool.exe"), new byte[100_000]);

        var g = Inspect(env, dir);
        Assert.Equal(Path.Combine(win64, "UnrealGame-Win64-Shipping.exe"), g.ExePath);
        Assert.False(g.IsUnity);
        Assert.True(g.IsX64);
    }

    [Fact]
    public void MissingExeIsLoggedOnce()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        var dir = Path.Combine(env.Root, "Empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Inspect(env, dir);
        Inspect(env, dir);
        Assert.Equal(1, log.Lines.Count(l => l.Text.Contains("no game exe found")));
    }
}

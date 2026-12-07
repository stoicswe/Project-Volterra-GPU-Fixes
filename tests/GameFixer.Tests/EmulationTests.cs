using GameFixer.Fixing;
using Xunit;

namespace GameFixer.Tests;

/// <summary>Windows on Arm emulation settings (Prism compatibility layers) per game exe.</summary>
public class EmulationTests
{
    private const int Other = 4242;

    // ------------------------------------------------------------ value merging

    [Theory]
    [InlineData(null, "~ ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC")]
    [InlineData("", "~ ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC")]
    [InlineData("~ RUNASADMIN", "~ RUNASADMIN ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC")]
    [InlineData("~ HIGHDPIAWARE ARM64STRICTEXECUTION", "~ HIGHDPIAWARE ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC")]
    public void StrictFlagsAreAddedAndOtherLayersKept(string? current, string expected) =>
        Assert.Equal(expected, EmulationSettings.Merge(current, Array.Empty<string>(), EmulationSettings.FlagsFor("strict")));

    [Fact]
    public void RemovingOurFlagsKeepsTheRestOrDeletesTheValue()
    {
        var strict = EmulationSettings.FlagsFor("strict");
        Assert.Equal("~ RUNASADMIN", EmulationSettings.Merge("~ RUNASADMIN ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC", strict, Array.Empty<string>()));
        Assert.Null(EmulationSettings.Merge("~ ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC", strict, Array.Empty<string>()));
    }

    [Fact]
    public void PresetsAreCheckedByName()
    {
        Assert.Empty(EmulationSettings.FlagsFor(null));
        Assert.Empty(EmulationSettings.FlagsFor(""));
        Assert.Empty(EmulationSettings.FlagsFor("default"));
        Assert.Equal(new[] { "ARM64SAFEEMULATION" }, EmulationSettings.FlagsFor("Safe"));
        Assert.Throws<ArgumentException>(() => EmulationSettings.FlagsFor("turbo"));
        Assert.All(EmulationSettings.Presets.Values.SelectMany(f => f), f => Assert.Contains(f, EmulationSettings.AllArm64Flags));
    }

    [Fact]
    public void ForeignFlagsAreDetected()
    {
        Assert.False(EmulationSettings.HasForeignArm64Flags(null, Array.Empty<string>()));
        Assert.False(EmulationSettings.HasForeignArm64Flags("~ RUNASADMIN", Array.Empty<string>()));
        Assert.True(EmulationSettings.HasForeignArm64Flags("~ ARM64HIDEAVX", Array.Empty<string>()));
        Assert.False(EmulationSettings.HasForeignArm64Flags("~ ARM64STRICTEXECUTION", new[] { "ARM64STRICTEXECUTION" }));
    }

    // ---------------------------------------------------------- the fix ladder

    private static (GameFixService S, GameInfo G, string Exe) OtherGame(TestEnv env, ushort machine = GameInspector.MachineX64, string? antiCheat = null)
    {
        var dir = env.AddGame(Other, "Other Game", "OtherGame", unity: false, machine: machine, antiCheat: antiCheat);
        var s = env.Service();
        s.Refresh();
        var g = s.Find(Other)!;
        s.Enable(g, 1, byUser: true);
        return (s, g, env.ExeOf(dir));
    }

    private static void ToTop(GameFixService s, GameInfo g)
    {
        while (s.State.For(g.AppId).Level < s.ProfileFor(g).MaxLevel)
            Assert.True(s.Escalate(g, "test crash").Ok);
    }

    [Fact]
    public void LowerLevelsLeaveEmulationAlone()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        Assert.Null(env.System.GetCompatLayers(exe));
        Assert.DoesNotContain(s.Journal.Changes, c => c.Kind == "Emulation");
    }

    [Fact]
    public void TopLevelTurnsOnStrictEmulationAndUndoRestoresThePlayersValue()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        env.System.CompatLayers[exe] = "~ RUNASADMIN";

        ToTop(s, g);
        Assert.Equal("~ RUNASADMIN ARM64STRICTEXECUTION ARM64BARRIERSX87_SIMD_ATOMIC", env.System.GetCompatLayers(exe));
        var change = Assert.Single(s.Journal.Changes, c => c.Kind == "Emulation");
        Assert.Equal("~ RUNASADMIN", change.OldValue);

        var o = s.UndoEverything(restartSteam: false);
        Assert.True(o.Ok, o.UserSummary);
        Assert.Equal("~ RUNASADMIN", env.System.GetCompatLayers(exe));
        Assert.DoesNotContain(s.Journal.Changes, c => c.Kind == "Emulation");
    }

    [Fact]
    public void TurningTheFixOffRemovesOurFlags()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        ToTop(s, g);
        Assert.NotNull(env.System.GetCompatLayers(exe));

        Assert.True(s.Disable(g, byUser: true).Ok);
        Assert.Null(env.System.GetCompatLayers(exe));
    }

    [Fact]
    public void PlayersOwnEmulationSettingsWin()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        env.System.CompatLayers[exe] = "~ ARM64HIDEAVX";
        ToTop(s, g);
        Assert.Equal("~ ARM64HIDEAVX", env.System.GetCompatLayers(exe));
        Assert.DoesNotContain(s.Journal.Changes, c => c.Kind == "Emulation");
    }

    [Fact]
    public void UndoAfterThePlayerAddedSomethingRemovesOnlyOurs()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        ToTop(s, g);
        env.System.CompatLayers[exe] += " HIGHDPIAWARE";

        Assert.True(s.UndoEverything(restartSteam: false).Ok);
        Assert.Equal("~ HIGHDPIAWARE", env.System.GetCompatLayers(exe));
    }

    [Fact]
    public void ThirtyTwoBitGamesGetEmulationSettingsButNoWrapper()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env, GameInspector.MachineX86);
        ToTop(s, g);
        Assert.Contains("ARM64STRICTEXECUTION", env.System.GetCompatLayers(exe));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "d3d12.dll")));
    }

    [Fact]
    public void NativeArmGamesAreLeftAlone()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env, GameInspector.MachineArm64);
        ToTop(s, g);
        Assert.Null(env.System.GetCompatLayers(exe));
    }

    [Fact]
    public void RegistryRefusalIsReportedAndTheRestStillWorks()
    {
        using var env = new TestEnv();
        var (s, g, exe) = OtherGame(env);
        while (s.State.For(g.AppId).Level < s.ProfileFor(g).MaxLevel - 1) s.Escalate(g, "test");
        env.System.CompatLayersThrows = true;

        var o = s.Escalate(g, "test");
        Assert.True(o.Has(Problem.EmulationNotChanged));
        Assert.Contains("emulation settings", o.UserSummary);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "gpuwrap.json")));
    }

    // ---------------------------------------------------------------- profiles

    [Fact]
    public void UnrealGamesGetTheUnrealProfile()
    {
        using var env = new TestEnv();
        var root = Path.Combine(env.SteamDir, "steamapps", "common", "Unreal Game");
        var win64 = Path.Combine(root, "MyProject", "Binaries", "Win64");
        Directory.CreateDirectory(win64);
        File.WriteAllBytes(Path.Combine(win64, "MyProject-Win64-Shipping.exe"), TestEnv.FakeExe(GameInspector.MachineX64));
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "appmanifest_777.acf"),
            "\"AppState\"\n{\n\t\"appid\"\t\t\"777\"\n\t\"name\"\t\t\"Unreal Game\"\n\t\"installdir\"\t\t\"Unreal Game\"\n}\n");
        var s = env.Service();
        s.Refresh();
        var g = s.Find(777)!;

        Assert.True(g.IsUnreal);
        var p = s.ProfileFor(g);
        Assert.Equal("Unreal game (default)", p.Name);
        Assert.Equal("", p.Level(1).LaunchOptions);
        Assert.Equal("-dx11", p.Level(2).LaunchOptions);
        Assert.Equal("strict", p.Level(p.MaxLevel).Emulation);
    }

    [Fact]
    public void BundledDefaultsEndWithStrictEmulation()
    {
        var store = new ProfileStore(TestEnv.RepoProfilesDir());
        foreach (var g in new[]
                 {
                     new GameInfo { AppId = 1, Name = "U", InstallDir = "", IsUnity = true },
                     new GameInfo { AppId = 1, Name = "R", InstallDir = "", IsUnreal = true },
                     new GameInfo { AppId = 1, Name = "O", InstallDir = "" },
                 })
        {
            var p = store.For(g);
            Assert.Equal("strict", p.Level(p.MaxLevel).Emulation);
            Assert.Equal("", p.Level(1).Emulation);
        }
    }

    [Fact]
    public void UnknownEmulationPresetSkipsTheProfile()
    {
        using var log = new LogCapture();
        var dir = Path.Combine(Path.GetTempPath(), "gf-emu-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "typo.json"),
                "{ \"name\": \"t\", \"steamAppIds\": [9], \"levels\": [ { \"emulation\": \"turbo\" } ] }");
            var store = new ProfileStore(dir);
            Assert.False(store.HasOwnProfile(9));
            Assert.True(log.Has("unknown emulation preset 'turbo'"), log.Dump());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void NewAntiCheatMarkersAreFound()
    {
        using var env = new TestEnv();
        env.AddGame(Other, "EA Game", "EAGame", unity: false);
        File.WriteAllText(Path.Combine(env.SteamDir, "steamapps", "common", "EAGame", "EAAntiCheat.GameServiceLauncher.exe"), "x");
        var s = env.Service();
        s.Refresh();
        Assert.Equal("EAAntiCheat.GameServiceLauncher.exe", s.Find(Other)!.AntiCheat);
    }
}

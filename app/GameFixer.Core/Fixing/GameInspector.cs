using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>Looks inside a game folder: which exe, Unity or not, x64 or not, anti-cheat, other mods.</summary>
public static class GameInspector
{
    public const ushort MachineX64 = 0x8664;
    public const ushort MachineArm64 = 0xAA64;
    public const ushort MachineX86 = 0x014C;

    public static readonly string[] ProxyDlls = { "dxgi.dll", "d3d11.dll", "d3d12.dll" };
    public const string ConfigFileName = "gpuwrap.json";
    public const string ConfigMarker = "\"writtenBy\": \"Game Fixer\"";

    private static readonly string[] AntiCheatMarkers =
    {
        "EasyAntiCheat", "BattlEye", "EasyAntiCheat_EOS_Setup.exe", "start_protected_game.exe",
        "BEService_x64.exe", "mhypbase.dll", "xigncode", "nProtect",
        // EA Javelin, PunkBuster, nProtect GameGuard, Tencent ACE (Dec 2026 research:
        // kernel anti-cheat without an Arm64 driver blocks the game on Windows on Arm).
        "EAAntiCheat.GameServiceLauncher.exe", "EAAntiCheat.Installer.exe", "PnkBstrA.exe",
        "GameGuard", "AntiCheatExpert",
    };

    private static readonly string[] NotTheGame =
    {
        "UnityCrashHandler64.exe", "UnityCrashHandler32.exe", "CrashReportClient.exe",
        "start_protected_game.exe", "EasyAntiCheat_EOS_Setup.exe",
        "EpicWebHelper.exe", "UnrealCEFSubProcess.exe", "UE4PrereqSetup_x64.exe", "UEPrereqSetup_x64.exe",
    };

    /// <summary>Warnings already logged by this process; the watcher re-inspects every minute.</summary>
    private static readonly HashSet<string> Warned = new();

    private static void WarnOnce(string text)
    {
        lock (Warned)
            if (!Warned.Add(text)) return;
        AppLog.Warn("inspect", text);
    }

    /// <summary>Fills in what we know about the game. Never throws: a folder we
    /// can't read just leaves ExePath null, and the reason is logged.</summary>
    public static void Inspect(GameInfo g, ISystem system)
    {
        try
        {
            g.ExePath = FindExe(g.InstallDir, out bool unity);
            g.IsUnity = unity;
            g.IsUnreal = !unity && g.ExePath != null && IsUnrealExe(g.ExePath);
            g.ExeMachine = g.ExePath != null ? PeMachine(g.ExePath) : (ushort)0;
            g.IsX64 = g.ExeMachine == MachineX64;
            g.AntiCheat = AntiCheatMarkers.FirstOrDefault(m =>
                Directory.Exists(Path.Combine(g.InstallDir, m)) || File.Exists(Path.Combine(g.InstallDir, m)));
            if (g.ExePath == null)
            {
                WarnOnce($"{g.Name}: no game exe found in {g.InstallDir}");
                return;
            }
            var dir = Path.GetDirectoryName(g.ExePath)!;
            g.ForeignProxy = ProxyDlls.Select(d => Path.Combine(dir, d))
                                      .FirstOrDefault(p => File.Exists(p) && !IsOurFile(p, system));
            if (unity) ReadUnityAppInfo(g);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("inspect", $"{g.Name}: could not read {g.InstallDir}", ex);
        }
    }

    /// <summary>Unity games: Foo.exe next to Foo_Data\ and UnityPlayer.dll.
    /// Others: the biggest exe in the top folder.</summary>
    internal static string? FindExe(string dir, out bool unity)
    {
        unity = false;
        if (!Directory.Exists(dir)) return null;
        var exes = Directory.GetFiles(dir, "*.exe")
            .Where(e => !NotTheGame.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase))
            .Where(e => !Path.GetFileName(e).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var exe in exes)
        {
            var data = Path.Combine(dir, Path.GetFileNameWithoutExtension(exe) + "_Data");
            if (Directory.Exists(data) && File.Exists(Path.Combine(dir, "UnityPlayer.dll")))
            {
                unity = true;
                return exe;
            }
        }
        // Unreal: the real game is <Project>\Binaries\Win64\<Project>(-Win64-Shipping).exe;
        // a top-level exe, if any, only starts that one. The proxies must sit next
        // to the real exe, and the watcher matches it by name.
        var unreal = UnrealExe(dir);
        if (unreal != null) return unreal;
        return exes.OrderByDescending(e => new FileInfo(e).Length).FirstOrDefault();
    }

    /// <summary>The exe sits in &lt;Project&gt;\Binaries\Win64\, the layout every packaged Unreal game uses.</summary>
    internal static bool IsUnrealExe(string exe)
    {
        var win64 = Path.GetDirectoryName(exe);
        var binaries = win64 == null ? null : Path.GetDirectoryName(win64);
        if (win64 == null || binaries == null) return false;
        return Path.GetFileName(win64).Equals("Win64", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(binaries).Equals("Binaries", StringComparison.OrdinalIgnoreCase);
    }

    private static string? UnrealExe(string dir)
    {
        var found = new List<string>();
        foreach (var project in Directory.EnumerateDirectories(dir))
        {
            if (Path.GetFileName(project).Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
            var win64 = Path.Combine(project, "Binaries", "Win64");
            if (!Directory.Exists(win64)) continue;
            found.AddRange(Directory.GetFiles(win64, "*.exe")
                .Where(e => !NotTheGame.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase)));
        }
        return found
            .OrderByDescending(e => Path.GetFileNameWithoutExtension(e).EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => new FileInfo(e).Length)
            .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static void ReadUnityAppInfo(GameInfo g)
    {
        // <Game>_Data\app.info holds two lines: company name, product name. Unity uses
        // them for %USERPROFILE%\AppData\LocalLow\<company>\<product> (Player.log).
        var info = Path.Combine(Path.GetDirectoryName(g.ExePath!)!,
                                Path.GetFileNameWithoutExtension(g.ExePath) + "_Data", "app.info");
        if (!File.Exists(info))
        {
            AppLog.Info("inspect", $"{g.Name}: no app.info, Unity crash logs won't be checked");
            return;
        }
        var lines = File.ReadAllLines(info);
        if (lines.Length >= 2 && lines[0].Trim().Length > 0 && lines[1].Trim().Length > 0)
        {
            g.UnityCompany = lines[0].Trim();
            g.UnityProduct = lines[1].Trim();
        }
    }

    /// <summary>PE machine field: 0x8664 x64, 0xAA64 ARM64, 0x14C x86. 0 when the
    /// file isn't a readable PE image (truncated, locked, not an exe).</summary>
    public static ushort PeMachine(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return 0;
            fs.Position = 0x3C;
            int pe = br.ReadInt32();
            if (pe <= 0 || pe > fs.Length - 6) return 0;
            fs.Position = pe;
            if (br.ReadUInt32() != 0x00004550) return 0;
            return br.ReadUInt16();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("inspect", $"could not read {path}", ex);
            return 0;
        }
    }

    /// <summary>Our proxy DLLs (by version resource) or our gpuwrap.json (by marker).</summary>
    public static bool IsOurFile(string path, ISystem system)
    {
        try
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return File.ReadAllText(path).Contains(ConfigMarker);
            return system.IsWrapperBinary(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("inspect", $"could not check {path}", ex);
            return false;
        }
    }
}

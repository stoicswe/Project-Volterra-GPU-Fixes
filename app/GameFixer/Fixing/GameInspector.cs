using System.Diagnostics;

namespace GameFixer.Fixing;

/// <summary>Looks inside a game folder: which exe, Unity or not, x64 or not, anti-cheat, other mods.</summary>
public static class GameInspector
{
    public const string WrapperProductName = "Volterra GPU Wrapper";
    public static readonly string[] ProxyDlls = { "dxgi.dll", "d3d11.dll", "d3d12.dll" };

    private static readonly string[] AntiCheatMarkers =
    {
        "EasyAntiCheat", "BattlEye", "EasyAntiCheat_EOS_Setup.exe", "start_protected_game.exe",
        "BEService_x64.exe", "mhypbase.dll", "xigncode", "nProtect",
    };

    private static readonly string[] NotTheGame =
    {
        "UnityCrashHandler64.exe", "UnityCrashHandler32.exe", "CrashReportClient.exe",
        "start_protected_game.exe", "EasyAntiCheat_EOS_Setup.exe",
    };

    public static void Inspect(GameInfo g)
    {
        try
        {
            g.ExePath = FindExe(g.InstallDir, out bool unity);
            g.IsUnity = unity;
            g.IsX64 = g.ExePath != null && PeMachine(g.ExePath) == 0x8664;
            g.AntiCheat = AntiCheatMarkers.FirstOrDefault(m =>
                Directory.Exists(Path.Combine(g.InstallDir, m)) || File.Exists(Path.Combine(g.InstallDir, m)));
            if (g.ExePath != null)
            {
                var dir = Path.GetDirectoryName(g.ExePath)!;
                g.ForeignProxy = ProxyDlls.Select(d => Path.Combine(dir, d))
                                          .FirstOrDefault(p => File.Exists(p) && !IsOurFile(p));
                if (unity) ReadUnityAppInfo(g);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"inspect {g.Name}: {ex.Message}");
        }
    }

    /// <summary>Unity games: Foo.exe next to Foo_Data\. Others: the biggest exe in the top folder.</summary>
    private static string? FindExe(string dir, out bool unity)
    {
        unity = false;
        var exes = Directory.GetFiles(dir, "*.exe")
            .Where(e => !NotTheGame.Contains(Path.GetFileName(e), StringComparer.OrdinalIgnoreCase))
            .Where(e => !Path.GetFileName(e).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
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
        return exes.OrderByDescending(e => new FileInfo(e).Length).FirstOrDefault();
        // [untested] Many non-Unity games keep the real exe in a subfolder
        // (e.g. Unreal: Binaries\Win64). Phase 3 profiles can name the exe explicitly.
    }

    private static void ReadUnityAppInfo(GameInfo g)
    {
        // <Game>_Data\app.info holds two lines: company name, product name. Unity uses
        // them for %USERPROFILE%\AppData\LocalLow\<company>\<product> (Player.log).
        var info = Path.Combine(Path.GetDirectoryName(g.ExePath!)!,
                                Path.GetFileNameWithoutExtension(g.ExePath) + "_Data", "app.info");
        if (!File.Exists(info)) return;
        var lines = File.ReadAllLines(info);
        if (lines.Length >= 2)
        {
            g.UnityCompany = lines[0].Trim();
            g.UnityProduct = lines[1].Trim();
        }
    }

    /// <summary>PE machine field: 0x8664 x64, 0xAA64 ARM64, 0x14C x86.</summary>
    public static ushort PeMachine(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (br.ReadUInt16() != 0x5A4D) return 0;
        fs.Position = 0x3C;
        fs.Position = br.ReadInt32();
        if (br.ReadUInt32() != 0x00004550) return 0;
        return br.ReadUInt16();
    }

    public const string ConfigMarker = "\"writtenBy\": \"Game Fixer\"";

    public static bool IsOurFile(string path)
    {
        try
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return File.ReadAllText(path).Contains(ConfigMarker);
            return FileVersionInfo.GetVersionInfo(path).ProductName == WrapperProductName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

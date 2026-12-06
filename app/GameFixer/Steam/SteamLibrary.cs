using System.Diagnostics;
using Microsoft.Win32;

namespace GameFixer.Steam;

/// <summary>Finds Steam, its library folders and installed games.</summary>
public static class SteamLibrary
{
    public static string? FindSteamDir()
    {
        var path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                   ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string
                   ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string;
        if (path == null) return null;
        path = path.Replace('/', '\\');
        return Directory.Exists(path) ? path : null;
    }

    public static IEnumerable<string> LibraryFolders(string steamDir)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamDir };
        yield return steamDir;
        var file = Path.Combine(steamDir, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(file)) yield break;
        VdfObject root;
        try { root = Vdf.Load(file); }
        catch (Exception ex) when (ex is IOException or FormatException)
        {
            AppLog.Write($"libraryfolders.vdf unreadable: {ex.Message}");
            yield break;
        }
        var folders = root.GetObject("libraryfolders");
        if (folders == null) yield break;
        foreach (var (_, value) in folders.Entries)
        {
            // New format: "0" { "path" "D:\\SteamLibrary" ... }. Old format: "1" "D:\\SteamLibrary".
            var p = value is VdfObject o ? o.GetString("path") : value as string;
            if (p != null && Directory.Exists(p) && seen.Add(p)) yield return p;
        }
    }

    /// <summary>Installed games from every library's appmanifest_*.acf.</summary>
    public static List<(int AppId, string Name, string InstallDir)> InstalledGames(string steamDir)
    {
        var result = new List<(int, string, string)>();
        foreach (var lib in LibraryFolders(steamDir))
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    var st = Vdf.Load(acf).GetObject("AppState");
                    if (st == null || !int.TryParse(st.GetString("appid"), out var id)) continue;
                    var name = st.GetString("name") ?? $"App {id}";
                    var dir = Path.Combine(apps, "common", st.GetString("installdir") ?? "");
                    if (Directory.Exists(dir) && !IsTool(name)) result.Add((id, name, dir));
                }
                catch (Exception ex) when (ex is IOException or FormatException)
                {
                    AppLog.Write($"skip {acf}: {ex.Message}");
                }
            }
        }
        return result.OrderBy(g => g.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Steam installs runtimes and redistributables as "apps"; hide them.
    private static bool IsTool(string name) =>
        name.StartsWith("Steamworks Common", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase);

    public static bool IsSteamRunning() => Process.GetProcessesByName("steam").Length > 0;

    /// <summary>Asks Steam to exit and waits for it. Returns false if it is still running.</summary>
    public static bool ShutdownSteam(string steamDir, TimeSpan timeout)
    {
        if (!IsSteamRunning()) return true;
        AppLog.Write("asking Steam to shut down");
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(steamDir, "steam.exe"), "-shutdown") { UseShellExecute = false });
        }
        catch (Exception ex) { AppLog.Write($"steam -shutdown failed: {ex.Message}"); }
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsSteamRunning()) return true;
            Thread.Sleep(500);
        }
        return !IsSteamRunning();
    }

    public static void StartSteam(string steamDir)
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(steamDir, "steam.exe")) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Write($"could not restart Steam: {ex.Message}"); }
    }
}

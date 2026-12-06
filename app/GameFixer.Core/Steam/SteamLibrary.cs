using GameFixer.Platform;

namespace GameFixer.Steam;

/// <summary>Reads Steam's library folders and installed games from disk.
/// Finding, closing and starting Steam itself is in <see cref="ISystem"/>.</summary>
public static class SteamLibrary
{
    public static IEnumerable<string> LibraryFolders(string steamDir)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamDir };
        var result = new List<string> { steamDir };
        var file = Path.Combine(steamDir, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(file)) return result;
        VdfObject root;
        try { root = Vdf.Load(file); }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            // Games in the main Steam folder are still found.
            AppLog.Warn("steam", $"libraryfolders.vdf unreadable, only scanning {steamDir}", ex);
            return result;
        }
        var folders = root.GetObject("libraryfolders");
        if (folders == null) return result;
        foreach (var (_, value) in folders.Entries)
        {
            // New format: "0" { "path" "D:\\SteamLibrary" ... }. Old format: "1" "D:\\SteamLibrary".
            var p = value is VdfObject o ? o.GetString("path") : value as string;
            if (p == null) continue;
            if (!Directory.Exists(p))
            {
                AppLog.Info("steam", $"library folder {p} not found (unplugged drive?), skipping");
                continue;
            }
            if (seen.Add(p)) result.Add(p);
        }
        return result;
    }

    /// <summary>Installed games from every library's appmanifest_*.acf.
    /// A broken manifest skips that one game, never the whole list.</summary>
    public static List<(int AppId, string Name, string InstallDir)> InstalledGames(string steamDir)
    {
        var result = new List<(int, string, string)>();
        var ids = new HashSet<int>();
        foreach (var lib in LibraryFolders(steamDir))
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    var st = Vdf.Load(acf).GetObject("AppState");
                    if (st == null || !int.TryParse(st.GetString("appid"), out var id))
                    {
                        AppLog.Warn("steam", $"{acf}: no AppState/appid, skipping");
                        continue;
                    }
                    var name = st.GetString("name") ?? $"App {id}";
                    var installDir = st.GetString("installdir");
                    if (string.IsNullOrWhiteSpace(installDir)) continue;
                    var dir = Path.Combine(apps, "common", installDir);
                    if (!Directory.Exists(dir) || IsTool(name) || !ids.Add(id)) continue;
                    result.Add((id, name, dir));
                }
                catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
                {
                    AppLog.Warn("steam", $"{acf} unreadable, skipping that game", ex);
                }
            }
        }
        return result.OrderBy(g => g.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Steam installs runtimes and redistributables as "apps"; hide them.
    internal static bool IsTool(string name) =>
        name.StartsWith("Steamworks Common", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase);
}

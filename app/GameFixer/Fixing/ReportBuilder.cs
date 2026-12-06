using System.IO.Compression;
using System.Text;

namespace GameFixer.Fixing;

/// <summary>"Save a report": one zip on the Desktop with everything needed to
/// diagnose a crash, so the user never has to find log files.</summary>
public static class ReportBuilder
{
    public static string Build(GameFixService service)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var zipPath = Path.Combine(desktop, $"GameFixer-report-{DateTime.Now:yyyy-MM-dd-HHmm}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        AddFile(zip, AppPaths.StateFile, "state.json");
        AddFile(zip, AppPaths.UserJournalFile, "changes.json");
        AddFile(zip, AppPaths.AppLogFile, "gamefixer.log");
        AddFile(zip, AppPaths.SystemJournalFile, "system-changes.json");
        AddFolder(zip, AppPaths.WrapperLogsDir, "wrapper-logs", maxBytes: 50 << 20);

        var summary = new StringBuilder();
        summary.AppendLine($"Game Fixer report {DateTime.Now:u}");
        summary.AppendLine($"Windows {Environment.OSVersion.Version}, {Environment.ProcessorCount} cores");
        summary.AppendLine($"GPU timeout settings applied: {SystemTweaks.IsApplied()}");
        summary.AppendLine($"GPU resets (event 4101) in the last 7 days: {CrashWatcher.GpuResetSince(DateTime.UtcNow.AddDays(-7))}");
        foreach (var g in service.Games)
        {
            var st = service.State.For(g.AppId);
            if (!st.Enabled && st.LastCrashUtc == null) continue;
            summary.AppendLine();
            summary.AppendLine($"{g.Name} (app {g.AppId})");
            summary.AppendLine($"  exe={g.ExePath} unity={g.IsUnity} x64={g.IsX64} antiCheat={g.AntiCheat} otherMod={g.ForeignProxy}");
            summary.AppendLine($"  {service.Describe(g)}");
            summary.AppendLine($"  last crash: {st.LastCrashUtc:u} {st.LastCrashReason}");
            if (g.UnityCompany != null && g.UnityProduct != null)
            {
                var dir = CrashWatcher.UnityLogDir(g.UnityCompany, g.UnityProduct);
                AddFile(zip, Path.Combine(dir, "Player.log"), $"games/{g.AppId}/Player.log");
                AddFile(zip, Path.Combine(dir, "Player-prev.log"), $"games/{g.AppId}/Player-prev.log");
                AddFolder(zip, Path.Combine(Path.GetTempPath(), g.UnityCompany, g.UnityProduct, "Crashes"),
                          $"games/{g.AppId}/Crashes", maxBytes: 200 << 20);
            }
        }
        var entry = zip.CreateEntry("summary.txt");
        using (var w = new StreamWriter(entry.Open())) w.Write(summary.ToString());
        return zipPath;
    }

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        try
        {
            if (!File.Exists(path)) return;
            // Games keep their logs open; copy with sharing instead of CreateEntryFromFile.
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = zip.CreateEntry(name).Open();
            src.CopyTo(dst);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"report: skipped {path}: {ex.Message}");
        }
    }

    private static void AddFolder(ZipArchive zip, string dir, string prefix, long maxBytes)
    {
        if (!Directory.Exists(dir)) return;
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                                   .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            total += new FileInfo(f).Length;
            if (total > maxBytes) break;  // newest first, so the cap drops the oldest
            AddFile(zip, f, prefix + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/'));
        }
    }
}

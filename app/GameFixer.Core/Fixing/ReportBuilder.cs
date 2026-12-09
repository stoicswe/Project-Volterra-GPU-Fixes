using System.IO.Compression;
using System.Text;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>"Save a report": one zip with everything needed to diagnose a
/// crash, so the player never has to find log files. Missing or locked files
/// are skipped and listed in summary.txt; they never stop the report.</summary>
public static class ReportBuilder
{
    /// <summary>Limit for crash dumps and reports, which can be large.</summary>
    public const long MaxExtraBytes = 100L << 20;

    public static string Build(GameFixService service, AppLayout layout, SystemTweaks tweaks, CrashDetector detector,
                               ISystem system, string outputDir, DateTime? now = null)
    {
        var stamp = now ?? DateTime.Now;
        Directory.CreateDirectory(outputDir);
        var zipPath = Path.Combine(outputDir, $"GameFixer-report-{stamp:yyyy-MM-dd-HHmmss}.zip");
        var skipped = new List<string>();
        long extraBytes = 0;
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddFile(zip, layout.StateFile, "state.json", skipped);
            AddFile(zip, layout.UserJournalFile, "changes.json", skipped);
            AddFile(zip, layout.AppLogFile, "gamefixer.log", skipped);
            AddFile(zip, layout.SystemJournalFile, "system-changes.json", skipped);
            AddFolder(zip, layout.WrapperLogsDir, "wrapper-logs", 50L << 20, skipped);

            var summary = new StringBuilder();
            summary.AppendLine($"Game Fixer report {stamp:u}");
            summary.AppendLine($"OS {Environment.OSVersion.Version}, {Environment.ProcessorCount} cores");
            summary.AppendLine($"Steam: {service.SteamDir ?? "not found"}");
            summary.AppendLine($"GPU timeout settings applied: {tweaks.IsApplied()}");
            string resets;
            try { resets = system.GpuResetSince(DateTime.UtcNow.AddDays(-7)) ? "yes" : "no"; }
            catch (Exception ex) { resets = $"unknown ({ex.Message})"; }
            summary.AppendLine($"GPU resets (event 4101) in the last 7 days: {resets}");
            summary.AppendLine($"Windows last started: {(system.LastBootUtc is DateTime boot ? boot.ToString("u") : "unknown")}");
            try
            {
                var crashes = system.SystemCrashesSince(DateTime.UtcNow.AddDays(-7));
                summary.AppendLine($"Unexpected restarts in the last 7 days: {(crashes.Count == 0 ? "none" : crashes.Count.ToString())}");
                foreach (var c in crashes.TakeLast(20)) summary.AppendLine($"  {c.TimeUtc:u} {c.Describe()}");
            }
            catch (Exception ex) { summary.AppendLine($"Unexpected restarts in the last 7 days: unknown ({ex.Message})"); }
            ListCrashFiles(summary);

            foreach (var g in service.Games)
            {
                var st = service.State.For(g.AppId);
                if (!st.Enabled && st.LastCrashUtc == null) continue;
                summary.AppendLine();
                summary.AppendLine($"{g.Name} (app {g.AppId})");
                summary.AppendLine($"  exe={g.ExePath} unity={g.IsUnity} machine=0x{g.ExeMachine:X4} antiCheat={g.AntiCheat} otherMod={g.ForeignProxy}");
                summary.AppendLine($"  {service.Describe(g)}");
                summary.AppendLine($"  last crash: {st.LastCrashUtc:u} {st.LastCrashReason}");
                if (st.SystemCrashes > 0)
                    summary.AppendLine($"  whole-PC crashes while running: {st.SystemCrashes} (lowest level: {st.SystemCrashLevel})");
                if (st.WrapperDisabled) summary.AppendLine($"  wrapper turned off: {st.WrapperDisabledReason}");
                if (g.UnityCompany != null && g.UnityProduct != null)
                {
                    var dir = detector.UnityLogDir(g.UnityCompany, g.UnityProduct);
                    AddFile(zip, Path.Combine(dir, "Player.log"), $"games/{g.AppId}/Player.log", skipped);
                    AddFile(zip, Path.Combine(dir, "Player-prev.log"), $"games/{g.AppId}/Player-prev.log", skipped);
                }
                // Crash folders, Windows crash dumps and error reports from the last two days.
                var recent = new GameRun(g, stamp.ToUniversalTime().AddDays(-2), stamp.ToUniversalTime(), null);
                foreach (var (src, path) in EvidenceFiles.For(layout, detector, Path.GetTempPath(), recent))
                {
                    if (src.StartsWith("unity/", StringComparison.Ordinal) || src.StartsWith("wrapper/", StringComparison.Ordinal)) continue;
                    long len = 0;
                    try { len = new FileInfo(path).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    if (extraBytes + len > MaxExtraBytes)
                    {
                        skipped.Add($"{path}: over the {MaxExtraBytes >> 20} MB limit");
                        continue;
                    }
                    extraBytes += len;
                    AddFile(zip, path, $"games/{g.AppId}/{src}", skipped);
                }
            }
            if (skipped.Count > 0)
            {
                summary.AppendLine();
                summary.AppendLine("Not included:");
                foreach (var s in skipped) summary.AppendLine($"  {s}");
            }
            var entry = zip.CreateEntry("summary.txt");
            using var w = new StreamWriter(entry.Open());
            w.Write(summary.ToString());
        }
        AppLog.Info("report", $"saved {zipPath} ({skipped.Count} item(s) skipped)");
        return zipPath;
    }

    /// <summary>Names (not contents: they need admin and can be huge) of Windows'
    /// own crash dumps, so a report shows whether Windows saved one.</summary>
    private static void ListCrashFiles(StringBuilder summary)
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(win)) return;
        foreach (var sub in new[] { "Minidump", Path.Combine("LiveKernelReports", "WATCHDOG"), "LiveKernelReports" })
        {
            var dir = Path.Combine(win, sub);
            try
            {
                if (!Directory.Exists(dir)) continue;
                var files = new DirectoryInfo(dir).EnumerateFiles("*.dmp").OrderByDescending(f => f.LastWriteTimeUtc).Take(10).ToList();
                if (files.Count == 0) continue;
                summary.AppendLine($"Crash dumps in {dir}:");
                foreach (var f in files) summary.AppendLine($"  {f.LastWriteTimeUtc:u} {f.Name} ({f.Length >> 10} KB)");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                summary.AppendLine($"Crash dumps in {dir}: can't list ({ex.Message})");
            }
        }
    }

    private static void AddFile(ZipArchive zip, string path, string name, List<string> skipped)
    {
        if (!File.Exists(path)) return;
        try
        {
            // Games keep their logs open; copy with sharing instead of CreateEntryFromFile.
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = zip.CreateEntry(name).Open();
            src.CopyTo(dst);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add($"{path}: {ex.Message}");
            AppLog.Warn("report", $"skipped {path}", ex);
        }
    }

    private static void AddFolder(ZipArchive zip, string dir, string prefix, long maxBytes, List<string> skipped)
    {
        if (!Directory.Exists(dir)) return;
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                                   .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            total += new FileInfo(f).Length;
            if (total > maxBytes)
            {
                skipped.Add($"{f}: over the {maxBytes >> 20} MB limit (older files dropped first)");
                continue;
            }
            AddFile(zip, f, prefix + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/'), skipped);
        }
    }
}

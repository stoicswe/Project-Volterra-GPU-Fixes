using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>
/// "Save the logs" for one failed game run: a single zip on the Desktop holding
/// the plain-language diagnosis (README.txt) and every log that run left, so
/// the player only has to send one file. Files that are missing, locked or too
/// big are listed in README.txt instead; they never stop the zip being made.
/// </summary>
public static class GameLogBundle
{
    /// <summary>Unity crash dumps can be hundreds of MB; anything past this is left out.</summary>
    public const long MaxTotalBytes = 100L << 20;
    public const int AppLogTailBytes = 512 * 1024;

    public static string Build(AppLayout layout, CrashDetector detector, string tempDir, GameFixService service,
                               GameRun run, CrashVerdict verdict, Diagnosis diagnosis, string outputDir, DateTime? now = null)
    {
        var stamp = now ?? DateTime.Now;
        Directory.CreateDirectory(outputDir);
        var safeName = string.Concat(run.Game.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '-' : ch));
        var zipPath = Path.Combine(outputDir, $"GameFixer-{safeName}-{stamp:yyyy-MM-dd-HHmmss}.zip");
        var skipped = new List<string>();
        long total = 0;

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            // Small text first, so a size cap only ever drops dumps.
            var files = EvidenceFiles.For(layout, detector, tempDir, run)
                .OrderBy(f => SafeLength(f.Path)).ToList();
            foreach (var (src, path) in files)
            {
                var len = SafeLength(path);
                if (total + len > MaxTotalBytes)
                {
                    skipped.Add($"{src}: {len >> 20} MB, over the {MaxTotalBytes >> 20} MB limit");
                    continue;
                }
                if (Copy(zip, path, src, skipped, 0)) total += len;
            }
            Copy(zip, layout.AppLogFile, "gamefixer.log", skipped, AppLogTailBytes);

            var st = service.State.For(run.Game.AppId);
            var info = new StringBuilder()
                .AppendLine($"Game Fixer log bundle {stamp:u}")
                .AppendLine($"Windows {Environment.OSVersion.Version}, {Environment.ProcessorCount} cores, 64-bit OS: {Environment.Is64BitOperatingSystem}")
                .AppendLine($"Steam: {service.SteamDir ?? "not found"}")
                .AppendLine($"Game: unity={run.Game.IsUnity} machine=0x{run.Game.ExeMachine:X4} antiCheat={run.Game.AntiCheat} otherMod={run.Game.ForeignProxy}")
                .AppendLine($"Fix: {service.Describe(run.Game)}")
                .AppendLine($"Fix state: {JsonSerializer.Serialize(st)}")
                .AppendLine($"Crash check: crashed={verdict.Crashed} wrapperSuspect={verdict.WrapperSuspect} reason={verdict.Reason}")
                .AppendLine($"Detail: {verdict.Detail}");
            Write(zip, "system.txt", info.ToString());

            var readme = new StringBuilder(diagnosis.ToText(run.Game, run));
            if (skipped.Count > 0)
            {
                readme.Append("\r\nNot included:\r\n");
                foreach (var s in skipped) readme.Append($"  {s}\r\n");
            }
            Write(zip, "README.txt", readme.ToString());
        }
        AppLog.Info("logs", $"saved {zipPath} for {run.Game.Name} ({diagnosis.Kind}, {skipped.Count} item(s) skipped)");
        return zipPath;
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(text);
    }

    /// <summary>Copies a file (or its last <paramref name="tailBytes"/>) with sharing, as games keep logs open.</summary>
    private static bool Copy(ZipArchive zip, string path, string name, List<string> skipped, int tailBytes)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (tailBytes > 0 && src.Length > tailBytes) src.Seek(src.Length - tailBytes, SeekOrigin.Begin);
            using var dst = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            src.CopyTo(dst);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add($"{name}: {ex.Message}");
            AppLog.Warn("logs", $"skipped {path}", ex);
            return false;
        }
    }
}

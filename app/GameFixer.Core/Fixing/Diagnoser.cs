using System.Text.RegularExpressions;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>What kind of failure a game run was, roughly from most to least specific.</summary>
public enum FailureKind
{
    WrapperBlockedStart,   // our DLLs stopped the game from starting
    GpuHung,               // TDR: the GPU took too long and Windows reset it
    GpuFault,              // GPU page fault / device reset
    DriverError,           // device removed / driver internal error
    DriverCrash,           // the game crashed inside the Qualcomm driver
    DriverCrashCaught,     // the wrapper caught a driver crash and the game kept going
    OutOfMemory,
    MissingComponent,      // DirectX component (debug layer, Agility SDK) missing
    GraphicsStartFailed,   // the game couldn't create its graphics device
    OpenGLMissing,         // the game needs desktop OpenGL; Qualcomm ships none
    GpuNotSupported,       // the game's own check rejected this GPU
    AntiCheatBlocked,      // anti-cheat refuses Windows on Arm; can't be fixed here
    FailedToStart,         // closed with an error right after starting
    GameCrash,             // crashed, cause not identified
    ShaderRejected,        // the driver rejected a pipeline (shader set) and the game then crashed
    ResetGuardStopped,     // repeated GPU resets; the wrapper refused new devices to protect Windows
    CpuInstruction,        // illegal instruction: the x64 emulator couldn't run a CPU instruction (AVX before 24H2)
    SystemCrash,           // the whole PC went down (graphics driver bugcheck or hard freeze) while the game ran
}

/// <summary>One fact found in a log, with where it came from.</summary>
public sealed record Evidence(string Source, string Line);

/// <summary>The plain-language explanation shown to the player and saved in the zip.</summary>
public sealed record Diagnosis(FailureKind Kind, string Title, string WhatHappened, string WhatToTry,
                               IReadOnlyList<Evidence> Evidence)
{
    public string ToText(GameInfo g, GameRun run) =>
        $"{Title}\r\n\r\n" +
        $"What happened: {WhatHappened}\r\n\r\n" +
        $"What to try: {WhatToTry}\r\n\r\n" +
        $"Game: {g.Name} (Steam app {g.AppId})\r\n" +
        $"Program: {g.ExePath}\r\n" +
        $"Started {run.StartUtc:u}, ended {run.EndUtc:u} ({(run.EndUtc - run.StartUtc).TotalSeconds:0} s), " +
        $"exit code {(run.ExitCode is int c ? $"0x{unchecked((uint)c):X8}" : "unknown")}\r\n\r\n" +
        "Evidence:\r\n" +
        (Evidence.Count == 0 ? "  (none found)\r\n" : string.Concat(Evidence.Select(e => $"  [{e.Source}] {e.Line}\r\n")));
}

/// <summary>
/// Reads the logs a failed run left behind (see <see cref="EvidenceFiles"/>) and
/// decides, in plain words, what most likely went wrong. Pure over its inputs so
/// every rule is unit-tested; missing or unreadable files only mean less evidence.
/// </summary>
public static class Diagnoser
{
    /// <summary>Names of the Qualcomm Adreno user-mode driver DLLs (qcdx*, e.g. qcdx11arm64xum.dll).</summary>
    private static readonly Regex DriverModule = new(@"\bqcdx\w+", RegexOptions.IgnoreCase);
    private static readonly Regex HrInLine = new(@"0x(887A00[0-9A-F]{2}|8007000E)", RegexOptions.IgnoreCase);

    public static Diagnosis Diagnose(GameInfo g, GameRun run, CrashVerdict verdict, IReadOnlyList<(string Source, string Text)> logs)
    {
        var ev = new List<Evidence> { new("watcher", verdict.Reason), new("watcher", verdict.Detail) };
        bool Find(Func<string, bool> match, out Evidence? hit, string? onlySource = null)
        {
            foreach (var (src, text) in logs)
            {
                if (onlySource != null && !src.Contains(onlySource, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var line in text.Split('\n'))
                {
                    var l = line.Trim();
                    if (l.Length > 0 && match(l)) { hit = new Evidence(src, l.Length > 400 ? l[..400] + "..." : l); return true; }
                }
            }
            hit = null;
            return false;
        }
        bool Has(string text, out Evidence? hit, string? onlySource = null) =>
            Find(l => l.Contains(text, StringComparison.OrdinalIgnoreCase), out hit, onlySource);

        Diagnosis Make(FailureKind kind, string title, string what, string tryThis, params Evidence?[] extra)
        {
            foreach (var e in extra) if (e != null && !ev.Contains(e)) ev.Add(e);
            // Add everything else that looks relevant, so the zip explains itself.
            foreach (var (src, text) in logs)
                foreach (var line in text.Split('\n'))
                {
                    var l = line.Trim();
                    if (ev.Count >= 40) break;
                    if (l.Contains("FATAL:") || l.Contains("CAUGHT") || l.Contains("DEVICE REMOVED") || l.Contains("DRED:")
                        || l.Contains("Crash!!!") || l.Contains("PIPELINE REJECTED") || l.Contains("MEMORY HIGH") || l.Contains("MEMORY CRITICAL")
                        || l.Contains("may treat this GPU as unsupported") || (HrInLine.IsMatch(l) && !l.Contains("-> 0x00000000")))
                    {
                        var e = new Evidence(src, l.Length > 400 ? l[..400] + "..." : l);
                        if (!ev.Contains(e)) ev.Add(e);
                    }
                }
            return new Diagnosis(kind, title, what, tryThis, ev);
        }

        var name = g.Name;
        uint? code = run.ExitCode is int c ? unchecked((uint)c) : null;

        if (verdict.WrapperSuspect)
        {
            Find(l => l.Contains("FATAL:"), out var fatal);
            return Make(FailureKind.WrapperBlockedStart, $"{name} couldn't start with crash protection",
                "Windows couldn't load Game Fixer's crash protection files for this game, so the game closed straight away.",
                "Crash protection has been turned off for this game. Start it again from Steam.", fatal);
        }

        if (verdict.SystemCrash)
        {
            bool graphics = verdict.Reason.Contains("VIDEO_", StringComparison.Ordinal);
            return Make(FailureKind.SystemCrash, $"Your PC restarted while {name} was running",
                graphics
                    ? "The graphics driver stopped responding, Windows couldn't restart it, and the whole PC restarted. This is a driver crash, not the game itself."
                    : "Windows went down while the game was running (black screen, then a restart). With a game running, the graphics driver is the most likely cause.",
                "Game Fixer stepped back to a gentler fix level. Lower the game's graphics settings and frame rate limit. If it happens again, save the logs and send them.");
        }

        if (verdict.Reason.StartsWith(CrashDetector.ResetGuardReason))
        {
            Find(l => l.Contains("RESET GUARD:"), out var guard);
            return Make(FailureKind.ResetGuardStopped, $"Game Fixer stopped {name} to protect Windows",
                "The graphics chip stopped responding several times in a minute. Windows crashes the whole PC if that keeps happening, so Game Fixer stopped the game from starting its graphics again.",
                "Wait a minute, then start the game again from Steam. Game Fixer will use a stronger fix (lower frame rate, less work per frame). If it happens again, lower the graphics settings and save the logs.",
                guard);
        }

        // Field reports (research doc, Dec 2026): EAC/BattlEye/Vanguard games say
        // "incompatible with ARM64" or fail in the anti-cheat service.
        if (Find(l => Regex.IsMatch(l, @"EasyAntiCheat|BattlEye|BEService|Vanguard|vgk\.sys|incompatible with ARM64|anti-?cheat.*(fail|error|not supported)",
                                   RegexOptions.IgnoreCase), out var antiCheat))
            return Make(FailureKind.AntiCheatBlocked, $"{name} is blocked by its anti-cheat",
                "This game's anti-cheat doesn't allow Windows on Arm PCs. It's not a graphics problem, and Game Fixer can't change it.",
                "Check whether the game has a mode without anti-cheat (Halo MCC does). Otherwise it won't run on this PC.", antiCheat);

        // Stormworks-style: "OpenGL 3.2 is required but your version is 0.0".
        if (Find(l => Regex.IsMatch(l, @"OpenGL\s*[\d.]+\s*(or (higher|later|newer)\s*)?is required|requires OpenGL|OpenGL version.*(too low|not supported)|your (OpenGL )?version is 0\.0|GL_VERSION.*1\.1\.0|wglCreateContext.*fail",
                                   RegexOptions.IgnoreCase), out var gl))
            return Make(FailureKind.OpenGLMissing, $"{name} needs OpenGL",
                "The game draws with OpenGL, and this PC's graphics driver doesn't include it.",
                "Install \"OpenCL, OpenGL and Vulkan Compatibility Pack\" from the Microsoft Store, then start the game again.", gl);

        // GPU reset reasons: the wrapper's DEVICE REMOVED line, the marker, or the exit code.
        if (!Find(l => l.Contains("DEVICE REMOVED"), out var removed))
            Find(l => Regex.IsMatch(l, @"device (reset|removed)|DXGI_ERROR_DEVICE_(REMOVED|RESET|HUNG)", RegexOptions.IgnoreCase)
                      && !l.Contains("watch"), out removed);
        var removal = removed?.Line ?? verdict.Reason;
        if (removal.Contains("887A0006", StringComparison.OrdinalIgnoreCase) || removal.Contains("DEVICE_HUNG") || code == 0x887A0006)
            return Make(FailureKind.GpuHung, $"{name}: the graphics chip stopped responding",
                "The graphics chip took too long on one piece of work, so Windows reset it and the game lost its picture.",
                "Game Fixer limits the frame rate and the work queued on the graphics chip to stop this. Lower graphics settings also help.",
                removed);
        Find(l => l.Contains("DRED: GPU page fault"), out var pageFault);
        if (pageFault != null || removal.Contains("887A0007", StringComparison.OrdinalIgnoreCase) || removal.Contains("DEVICE_RESET"))
            return Make(FailureKind.GpuFault, $"{name}: the graphics chip hit an error",
                "The graphics chip ran into a fault while drawing and Windows reset it. This is usually a driver problem with something the game draws.",
                "Game Fixer will try a stronger fix next time. Lowering graphics settings can also avoid the effect that triggers it.",
                removed, pageFault);
        if (removed != null || removal.Contains("887A0005", StringComparison.OrdinalIgnoreCase) || removal.Contains("887A0020", StringComparison.OrdinalIgnoreCase)
            || code is 0x887A0005 or 0x887A0020 || verdict.Reason.Contains("4101"))
            return Make(FailureKind.DriverError, $"{name}: the graphics driver restarted",
                "The graphics driver stopped working during the game and Windows restarted it.",
                "Start the game again. If it keeps happening, Game Fixer will try a stronger fix; also try lower graphics settings.",
                removed);

        if ((verdict.Crashed && Find(l => l.Contains("MEMORY CRITICAL"), out var oom)) || Has("Could not allocate memory", out oom) || Find(l => l.Contains("8007000E", StringComparison.OrdinalIgnoreCase)
                                                                     && !l.Contains("-> 0x00000000"), out oom))
            return Make(FailureKind.OutOfMemory, $"{name} ran out of memory",
                "The game asked for more memory than was available.",
                "Close other programs (especially web browsers) before playing, and lower the texture quality in the game.", oom);

        // Monster Hunter Rise-style: the game's own capability check says no.
        if (Find(l => Regex.IsMatch(l, @"(GPU|graphics (card|unit|device)|video card).{0,40}(is )?(not supported|unsupported)|unsupported (GPU|graphics (card|unit|device)|video card)|does not meet the minimum|DirectX 12 Ultimate|mesh shader",
                                   RegexOptions.IgnoreCase), out var unsupported))
            return Make(FailureKind.GpuNotSupported, $"{name} says this graphics chip isn't supported",
                "The game checked the graphics chip's features and refused to start. Some games need features this chip doesn't have, such as DirectX 12 Ultimate.",
                "Save the logs and send them. If the game only checks and doesn't really need the feature, a future Game Fixer update may get past it.", unsupported);

        if (Find(l => l.Contains("887A002D", StringComparison.OrdinalIgnoreCase) && !l.Contains("GetDebugInterface"), out var missing))
            return Make(FailureKind.MissingComponent, $"{name} needs a DirectX part that isn't installed",
                "The game asked for a DirectX component this PC doesn't have.",
                "Run Windows Update, then try again. If it still fails, save the logs and send them.", missing);

        if (Find(l => Regex.IsMatch(l, @"(D3D1[12]CreateDevice|CreateDXGIFactory\d?|D3D11On12CreateDevice)\b.*-> 0x[89A-F]", RegexOptions.IgnoreCase), out var devFail)
            || Find(l => Regex.IsMatch(l, @"Failed to (create|initialize) (D3D|Direct3D|graphics|the graphics)|GfxDevice.*(fail|error)|No supported renderers found",
                                       RegexOptions.IgnoreCase), out devFail))
            return Make(FailureKind.GraphicsStartFailed, $"{name} couldn't start its graphics",
                "The game couldn't set up DirectX on this graphics chip.",
                "Game Fixer will switch the game to a more compatible graphics mode next time. Start it again from Steam.", devFail);

        Find(l => l.Contains("CAUGHT"), out var caught);
        if (Find(l => DriverModule.IsMatch(l), out var inDriver))
            return Make(FailureKind.DriverCrash, $"{name} crashed inside the graphics driver",
                "The game crashed while the Qualcomm graphics driver was running. This is a driver bug, not something you did.",
                "Game Fixer will try a stronger fix next time, which usually means switching the game to DirectX 11. Lower graphics settings can also help.",
                inDriver, caught);

        if (!verdict.Crashed && caught != null)
            return Make(FailureKind.DriverCrashCaught, $"Game Fixer stopped a driver crash in {name}",
                "The graphics driver crashed during a call the game didn't need, and Game Fixer kept the game running.",
                "Nothing to do. If the game looked wrong afterwards, save the logs and send them.", caught);

        if (verdict.Crashed && Find(l => l.Contains("PIPELINE REJECTED"), out var rejected))
            return Make(FailureKind.ShaderRejected, $"{name}: the graphics driver rejected one of its shaders",
                "The Qualcomm driver refused to build some of the game's shaders, and the game crashed soon after. The logs list what the game asked for.",
                "Game Fixer will try a stronger fix next time, which usually means switching the game to DirectX 11. Save the logs and send them so this can be fixed for everyone.",
                rejected);

        // STATUS_ILLEGAL_INSTRUCTION. Before the Windows 11 24H2 Prism update (KB5066835,
        // Oct 2025) x64 emulation had no AVX/AVX2, and games built for them stopped here.
        if (code == 0xC000001D || Find(l => Regex.IsMatch(l, @"\b(0x)?c000001d\b|illegal instruction", RegexOptions.IgnoreCase), out var illegal))
        {
            Find(l => Regex.IsMatch(l, @"\b(0x)?c000001d\b|illegal instruction", RegexOptions.IgnoreCase), out illegal);
            return Make(FailureKind.CpuInstruction, $"{name} used a processor feature this PC couldn't run",
                "The game ran a processor instruction that Windows' x64 emulation couldn't handle, so it stopped. Newer Windows versions handle many more of these (AVX and AVX2).",
                "Run Windows Update and install everything it offers, then start the game again. Game Fixer's strongest fix also switches the game to Windows' strictest emulation mode.",
                illegal);
        }

        if (verdict.Reason.StartsWith("closed with an error"))
            return Make(FailureKind.FailedToStart, $"{name} closed right after starting",
                "The game closed with an error a few seconds after it started.",
                "Start it again from Steam. If it keeps closing, save the logs and send them.");

        Has("Crash!!!", out var unityCrash);
        return Make(FailureKind.GameCrash, $"{name} crashed",
            "The game stopped unexpectedly. The logs didn't show a clear cause.",
            "Start it again. If it keeps crashing, save the logs and send them.", caught, unityCrash);
    }
}

/// <summary>Finds and reads the log files a run left behind.</summary>
public static class EvidenceFiles
{
    /// <summary>Largest part of a log that is read (the end, where crashes are).</summary>
    public const int TailBytes = 256 * 1024;

    /// <summary>(Source, path) for every file that belongs to this run, newest logs only.</summary>
    public static List<(string Source, string Path)> For(AppLayout layout, CrashDetector detector, string tempDir, GameRun run)
    {
        var files = new List<(string, string)>();
        var g = run.Game;
        var since = run.StartUtc.AddMinutes(-1);
        if (g.ExePath != null)
        {
            var dir = layout.WrapperLogDirFor(g.ExePath);
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    files.Add(("wrapper/" + Path.GetFileName(f), f));
        }
        if (g.UnityCompany is { } company && g.UnityProduct is { } product)
        {
            var udir = detector.UnityLogDir(company, product);
            foreach (var n in new[] { "Player.log", "Player-prev.log" })
            {
                var f = Path.Combine(udir, n);
                if (File.Exists(f)) files.Add(("unity/" + n, f));
            }
            // Unity writes crash folders (crash.dmp, error.log, Player.log copy) under
            // %TEMP%; some versions use the LocalLow log folder instead.
            foreach (var crashes in new[] { Path.Combine(tempDir, company, product, "Crashes"), Path.Combine(udir, "Crashes") })
                if (Directory.Exists(crashes))
                    foreach (var d in Directory.EnumerateDirectories(crashes).Where(d => Directory.GetLastWriteTimeUtc(d) >= since))
                        foreach (var f in Directory.EnumerateFiles(d))
                            files.Add(($"unity-crash/{Path.GetFileName(d)}/{Path.GetFileName(f)}", f));
        }
        if (g.ExePath != null)
        {
            var exe = Path.GetFileName(g.ExePath);
            var localAppData = Path.GetDirectoryName(layout.DataDir);
            var programData = Path.GetDirectoryName(layout.SystemDataDir);
            // Windows crash dumps (LocalDumps, see CrashDumps): <exe>.<pid>.dmp.
            if (localAppData != null)
            {
                var dumps = Path.Combine(localAppData, "CrashDumps");
                if (Directory.Exists(dumps))
                    foreach (var f in Directory.EnumerateFiles(dumps, exe + ".*.dmp").Where(f => File.GetLastWriteTimeUtc(f) >= since))
                        files.Add(("windows-dumps/" + Path.GetFileName(f), f));
            }
            // Windows Error Reporting: AppCrash_<exe>_... and AppHang_<exe>_... folders
            // (Report.wer is text: faulting module, exception code; hangs too).
            // WER shortens long exe names, so match on the start only.
            var stem = exe.Length > 20 ? exe[..20] : exe;
            foreach (var root in new[] { localAppData, programData }.Where(r => r != null))
                foreach (var sub in new[] { "ReportArchive", "ReportQueue" })
                {
                    var dir = Path.Combine(root!, "Microsoft", "Windows", "WER", sub);
                    if (!Directory.Exists(dir)) continue;
                    try
                    {
                        foreach (var d in Directory.EnumerateDirectories(dir)
                                     .Where(d => Path.GetFileName(d).StartsWith("AppCrash_" + stem, StringComparison.OrdinalIgnoreCase)
                                              || Path.GetFileName(d).StartsWith("AppHang_" + stem, StringComparison.OrdinalIgnoreCase))
                                     .Where(d => Directory.GetLastWriteTimeUtc(d) >= since))
                            foreach (var f in Directory.EnumerateFiles(d))
                                files.Add(($"windows-reports/{Path.GetFileName(d)}/{Path.GetFileName(f)}", f));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warn("diagnose", $"could not read {dir}", ex);
                    }
                }
        }
        return files;
    }

    /// <summary>Text of the readable logs among <paramref name="files"/> (binary files skipped).</summary>
    public static List<(string Source, string Text)> ReadText(IEnumerable<(string Source, string Path)> files)
    {
        var result = new List<(string, string)>();
        foreach (var (src, path) in files)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".log" or ".txt" or ".marker" or ".json" or ".xml" or ".wer" or "")) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(Math.Max(0, fs.Length - TailBytes), SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                result.Add((src, sr.ReadToEnd()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("diagnose", $"could not read {path}", ex);
            }
        }
        return result;
    }
}

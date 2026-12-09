using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>One finished run of a game, as the watcher saw it.</summary>
public sealed record GameRun(GameInfo Game, DateTime StartUtc, DateTime EndUtc, int? ExitCode);

/// <summary>What happened in that run.</summary>
/// <param name="Crashed">The game ended in a crash or GPU reset.</param>
/// <param name="WrapperSuspect">The way it failed points at our proxy DLLs (e.g. Windows
/// couldn't load them), so the fix is to turn the wrapper off, not to escalate.</param>
/// <param name="Reason">Short reason, shown in "Save a report" and the log.</param>
/// <param name="Detail">Everything we found, for the log.</param>
/// <param name="SystemCrash">The whole PC went down (bugcheck or hard freeze) while the game ran.</param>
public sealed record CrashVerdict(bool Crashed, bool WrapperSuspect, string Reason, string Detail, bool SystemCrash = false)
{
    public static CrashVerdict Normal(string detail) => new(false, false, "normal exit", detail);
}

/// <summary>
/// Decides whether a game run ended in a crash. Pure logic over files and the
/// exit code, so every case is unit-tested. Signals, strongest first:
/// Windows loader errors (our DLLs failed to load), the wrapper's
/// device-removed marker, Windows error exit codes, Unity crash reports and
/// Player.log, and Windows GPU-reset events (4101).
/// </summary>
public sealed class CrashDetector
{
    /// <summary>Start of the verdict reason when the wrapper's resetGuard stopped the game's graphics.</summary>
    public const string ResetGuardReason = "Game Fixer stopped the game's graphics after repeated GPU resets";

    private readonly AppLayout _layout;
    private readonly ISystem _system;
    private readonly string _tempDir;
    private readonly string _userProfileDir;

    /// <summary>Runs shorter than this that fail with a wrapper FATAL in the log are blamed on the wrapper.</summary>
    public static readonly TimeSpan EarlyExit = TimeSpan.FromSeconds(20);

    /// <summary>A non-zero exit sooner than this counts as "failed to start".</summary>
    public static readonly TimeSpan FailedStartWindow = TimeSpan.FromSeconds(15);

    public CrashDetector(AppLayout layout, ISystem system, string tempDir, string userProfileDir)
    {
        _layout = layout;
        _system = system;
        _tempDir = tempDir;
        _userProfileDir = userProfileDir;
    }

    /// <summary>NTSTATUS codes Windows uses when it couldn't load a DLL.
    /// If one of these ends a game we wrapped, our DLLs are the likely cause.</summary>
    public static readonly IReadOnlyDictionary<uint, string> LoaderFailures = new Dictionary<uint, string>
    {
        [0xC0000135] = "a DLL was not found (STATUS_DLL_NOT_FOUND)",
        [0xC0000139] = "a DLL is missing a function the game needs (STATUS_ENTRYPOINT_NOT_FOUND)",
        [0xC0000142] = "a DLL failed to start (STATUS_DLL_INIT_FAILED)",
        [0xC000007B] = "a DLL is the wrong type for this game (STATUS_INVALID_IMAGE_FORMAT)",
    };

    public static readonly IReadOnlyDictionary<uint, string> KnownCrashCodes = new Dictionary<uint, string>
    {
        [0xC0000005] = "access violation",
        [0xC0000409] = "fail-fast / stack buffer overrun",
        [0xC00000FD] = "stack overflow",
        [0xC0000374] = "heap corruption",
        [0xC000001D] = "illegal instruction",
        [0xC0000094] = "integer divide by zero",
        [0xE06D7363] = "unhandled C++ exception",
        [0x887A0005] = "GPU device removed",
        [0x887A0006] = "GPU device hung",
    };

    public CrashVerdict Evaluate(GameRun run)
    {
        var detail = new List<string> { $"ran {(run.EndUtc - run.StartUtc).TotalSeconds:0.#}s" };
        var exe = run.Game.ExePath ?? "";
        var wrapperLogDir = exe.Length > 0 ? _layout.WrapperLogDirFor(exe) : null;

        uint? code = run.ExitCode is int c ? unchecked((uint)c) : null;
        detail.Add(code is uint cc ? $"exit code 0x{cc:X8}" : "exit code unknown");

        // 1. Windows couldn't load something: likely our proxy DLLs.
        if (code is uint lc && LoaderFailures.TryGetValue(lc, out var loaderText))
            return new CrashVerdict(true, WrapperInstalled(run.Game), $"game didn't start: {loaderText}", Join(detail));

        // 2. The wrapper refused new graphics devices after repeated GPU resets
        //    (resetGuard), so the game couldn't carry on. More specific than 3.
        var guard = wrapperLogDir == null ? null : Path.Combine(wrapperLogDir, "reset-guard.marker");
        if (guard != null && File.Exists(guard) && File.GetLastWriteTimeUtc(guard) >= run.StartUtc)
        {
            var m = ParseResetGuardMarker(guard);
            detail.Add($"reset guard: {m}");
            return new CrashVerdict(true, false, $"{ResetGuardReason} ({m})", Join(detail));
        }

        // 3. The wrapper saw the GPU device removed during this run.
        var marker = wrapperLogDir == null ? null : Path.Combine(wrapperLogDir, "device-removed.marker");
        if (marker != null && File.Exists(marker) && File.GetLastWriteTimeUtc(marker) >= run.StartUtc)
        {
            var m = ParseMarker(marker);
            detail.Add($"marker: {m}");
            return new CrashVerdict(true, false, $"GPU reset ({m})", Join(detail));
        }

        // 4. Wrapper itself reported a fatal problem and the game died early.
        string fatalLine = "";
        var wrapperFatal = wrapperLogDir != null && WrapperLogHasFatal(wrapperLogDir, run.StartUtc, out fatalLine);
        if (wrapperFatal) detail.Add($"wrapper log: {fatalLine}");

        // 5. Windows error exit code.
        // 0xFFFFFFFF (-1) is a common "quit with error" code, not a crash by itself.
        bool errorExit = code is uint ec && ec >= 0xC0000000u && ec != 0xFFFFFFFFu;
        string? crashText = null;
        if (code is uint known && KnownCrashCodes.TryGetValue(known, out var t))
        {
            errorExit = true;
            crashText = t;
            detail.Add(t);
        }
        if (errorExit)
        {
            bool early = run.EndUtc - run.StartUtc < EarlyExit;
            return new CrashVerdict(true, wrapperFatal && early,
                                    $"crashed (exit code 0x{code:X8}{(crashText != null ? ", " + crashText : "")})", Join(detail));
        }

        // 4b. Closed with a (non-crash) error code within seconds: the game gave up
        // starting, e.g. after its graphics setup failed. Exit code 0 is a normal
        // quit or a launcher handing over, so it never counts.
        if (code is uint fc && fc != 0 && run.EndUtc - run.StartUtc < FailedStartWindow)
            return new CrashVerdict(true, wrapperFatal, $"closed with an error right after starting (exit code {(int)fc})", Join(detail));

        bool shortRun = run.EndUtc - run.StartUtc < FailedStartWindow;
        string? playerLog = run.Game.UnityCompany is { } co && run.Game.UnityProduct is { } pr
            ? Path.Combine(UnityLogDir(co, pr), "Player.log") : null;
        bool playerLogFresh = playerLog != null && File.Exists(playerLog) && File.GetLastWriteTimeUtc(playerLog) >= run.StartUtc;

        // 4c. A Unity game with our DLLs ended within seconds, not with exit code 0,
        // and neither Unity nor the wrapper wrote a line. Unity opens Player.log
        // first thing, so the game never got that far: Windows most likely
        // refused to load it with our DLLs (the loader's error box, then exit).
        if (playerLog != null && shortRun && code != 0 && !playerLogFresh && WrapperInstalled(run.Game)
            && !WrapperWroteSince(wrapperLogDir, run.StartUtc))
        {
            detail.Add("Player.log not written and no wrapper log during the run");
            return new CrashVerdict(true, true, "game closed right after starting, before it wrote its log", Join(detail));
        }

        // 6. Unity crash report or Player.log.
        if (run.Game.UnityCompany is { } company && run.Game.UnityProduct is { } product)
        {
            var crashes = Path.Combine(_tempDir, company, product, "Crashes");
            if (Directory.Exists(crashes))
            {
                var fresh = Directory.EnumerateDirectories(crashes).FirstOrDefault(d => Directory.GetCreationTimeUtc(d) >= run.StartUtc);
                if (fresh != null)
                {
                    detail.Add($"Unity crash report {fresh}");
                    return new CrashVerdict(true, false, "Unity crash report", Join(detail));
                }
            }
            var log = Path.Combine(UnityLogDir(company, product), "Player.log");
            if (File.Exists(log) && File.GetLastWriteTimeUtc(log) >= run.StartUtc && TailContains(log, "Crash!!!"))
            {
                detail.Add($"'Crash!!!' in {log}");
                return new CrashVerdict(true, false, "Unity crash in Player.log", Join(detail));
            }
            // 6b. Player.log stops mid-game (no shutdown lines) and the game didn't
            // exit with 0: it froze and was closed (Task Manager, power button) or
            // was killed. The last line says what it was doing, e.g. a settings change.
            if (playerLogFresh && !shortRun && code != 0)
            {
                var tail = Tail(log, 64 * 1024);
                if (tail != null && !UnityShutdownLines.Any(m => tail.Contains(m, StringComparison.Ordinal)))
                {
                    var last = LastLine(tail);
                    detail.Add($"Player.log ends without shutting down; last line: {last}");
                    return new CrashVerdict(true, false, $"game stopped without closing normally (it may have frozen); last log line: {last}", Join(detail));
                }
            }
        }

        // 7. Windows GPU reset while the game ran.
        try
        {
            if (_system.GpuResetSince(run.StartUtc))
            {
                detail.Add("Windows event 4101 during the run");
                return new CrashVerdict(true, false, "GPU reset (Windows event 4101)", Join(detail));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("crash", "could not read the Windows event log; GPU resets won't be detected", ex);
            detail.Add("event log unreadable");
        }

        return CrashVerdict.Normal(Join(detail));
    }

    /// <summary>Start of the verdict reason when the whole PC went down during the run.</summary>
    public const string SystemCrashReason = "the whole PC went down while the game was running";

    /// <summary>
    /// A run the watcher saw start but never saw end (still in running.json at the
    /// next watcher start). Null when Windows hasn't restarted since the game
    /// started: the watcher was only closed, so nothing is known about the run.
    /// Otherwise the System log decides: Kernel-Power 41 / EventLog 6008 /
    /// BugCheck 1001 after the start mean Windows went down; none means a normal
    /// restart or shutdown with the game open.
    /// </summary>
    public CrashVerdict? EvaluateInterrupted(GameInfo g, TrackedRun run)
    {
        var boot = _system.LastBootUtc;
        if (boot is not DateTime b || b <= run.StartUtc) return null;

        var detail = new List<string>
        {
            $"started {run.StartUtc:u} at fix level {run.Level}",
            $"Windows started again {b:u} (game ran at most {(b - run.StartUtc).TotalMinutes:0.#} min)",
        };
        var lastLine = UnityLastLineIfUnfinished(g, run.StartUtc);
        if (lastLine != null) detail.Add($"Player.log ends without shutting down; last line: {lastLine}");

        IReadOnlyList<SystemCrashEvent> events;
        try
        {
            // Windows logs these during the next start, so allow a few minutes after boot.
            events = _system.SystemCrashesSince(run.StartUtc).Where(e => e.TimeUtc <= b.AddMinutes(10)).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn("crash", "could not read the Windows event log; using the game's log to tell a crash from a restart", ex);
            detail.Add("event log unreadable");
            return lastLine != null
                ? new CrashVerdict(true, false, $"{SystemCrashReason} (Windows restarted and the game's log stops mid-game)", Join(detail), SystemCrash: true)
                : CrashVerdict.Normal(Join(detail));
        }

        if (events.Count == 0)
        {
            detail.Add("no unexpected-shutdown events: Windows was restarted or shut down normally");
            return CrashVerdict.Normal(Join(detail));
        }
        foreach (var e in events) detail.Add($"{e.TimeUtc:u} {e.Describe()}");
        var best = events.FirstOrDefault(e => e.BugcheckCode != 0) ?? events[0];
        return new CrashVerdict(true, false, $"{SystemCrashReason} ({best.Describe()})", Join(detail), SystemCrash: true);
    }

    /// <summary>Last line of a Unity game's Player.log written since then, when the log has no shutdown lines.</summary>
    private string? UnityLastLineIfUnfinished(GameInfo g, DateTime sinceUtc)
    {
        if (g.UnityCompany is not { } company || g.UnityProduct is not { } product) return null;
        var log = Path.Combine(UnityLogDir(company, product), "Player.log");
        if (!File.Exists(log) || File.GetLastWriteTimeUtc(log) < sinceUtc) return null;
        var tail = Tail(log, 64 * 1024);
        if (tail == null || UnityShutdownLines.Any(m => tail.Contains(m, StringComparison.Ordinal))) return null;
        return LastLine(tail);
    }

    public string UnityLogDir(string company, string product) =>
        Path.Combine(_userProfileDir, "AppData", "LocalLow", company, product);

    private bool WrapperInstalled(GameInfo g) =>
        g.ExePath != null && GameInspector.ProxyDlls.Any(d => File.Exists(Path.Combine(Path.GetDirectoryName(g.ExePath)!, d)));

    /// <summary>"resets=2 refused=D3D12CreateDevice" -> "2 resets in a minute, refused D3D12CreateDevice".</summary>
    internal static string ParseResetGuardMarker(string path)
    {
        try
        {
            var kv = File.ReadAllLines(path).Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last()[1].Trim(), StringComparer.OrdinalIgnoreCase);
            return $"{kv.GetValueOrDefault("resets") ?? "?"} resets in a minute, refused {kv.GetValueOrDefault("refused") ?? "a new device"}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"marker unreadable: {ex.Message}";
        }
    }

    /// <summary>"api=d3d12 reason=0x887A0006" -> "DirectX 12, DXGI_ERROR_DEVICE_HUNG".</summary>
    internal static string ParseMarker(string path)
    {
        try
        {
            var kv = File.ReadAllLines(path)
                .Select(l => l.Split('=', 2))
                .Where(p => p.Length == 2)
                // A key written twice (e.g. two removals in one run): the last one wins.
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last()[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var api = kv.GetValueOrDefault("api") switch { "d3d12" => "DirectX 12", "d3d11" => "DirectX 11", var a => a ?? "unknown API" };
            var reason = kv.GetValueOrDefault("reason") ?? "unknown reason";
            return $"{api}, {HrName(reason)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"marker unreadable: {ex.Message}";
        }
    }

    internal static string HrName(string hex) => hex.ToUpperInvariant() switch
    {
        "0X887A0005" => "DXGI_ERROR_DEVICE_REMOVED",
        "0X887A0006" => "DXGI_ERROR_DEVICE_HUNG (GPU took too long)",
        "0X887A0007" => "DXGI_ERROR_DEVICE_RESET (GPU fault)",
        "0X887A0020" => "DXGI_ERROR_DRIVER_INTERNAL_ERROR",
        "0X8007000E" => "E_OUTOFMEMORY",
        _ => hex,
    };

    private static bool WrapperLogHasFatal(string dir, DateTime sinceUtc, out string line)
    {
        line = "";
        if (!Directory.Exists(dir)) return false;
        foreach (var log in Directory.EnumerateFiles(dir, "*.log"))
        {
            if (log.EndsWith(".previous.log", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.GetLastWriteTimeUtc(log) < sinceUtc) continue;
            try
            {
                using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                string? l;
                while ((l = sr.ReadLine()) != null)
                    if (l.Contains("FATAL:")) { line = l.Trim(); return true; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("crash", $"could not read {log}", ex);
            }
        }
        return false;
    }

    /// <summary>Lines Unity writes while quitting normally (Mono and IL2CPP players).</summary>
    internal static readonly string[] UnityShutdownLines =
    {
        "ShutdownInProgress", "Cleanup mono", "Cleanup current backend", "Quitting", "OnApplicationQuit",
    };

    private static bool WrapperWroteSince(string? dir, DateTime sinceUtc)
    {
        try
        {
            return dir != null && Directory.Exists(dir)
                && Directory.EnumerateFiles(dir).Any(f => File.GetLastWriteTimeUtc(f) >= sinceUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("crash", $"could not read {dir}", ex);
            return true;  // can't tell: don't blame the wrapper
        }
    }

    private static string? Tail(string path, int bytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - bytes), SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("crash", $"could not read {path}", ex);
            return null;
        }
    }

    private static string LastLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return line.Length > 160 ? line[..157] + "..." : line;
    }

    private static bool TailContains(string path, string text)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 256 * 1024), SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd().Contains(text, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("crash", $"could not read {path}", ex);
            return false;
        }
    }

    private static string Join(List<string> parts) => string.Join("; ", parts);
}

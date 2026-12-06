using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>
/// The failed-game log tool. After every game run the watcher calls
/// <see cref="Check"/>: if the run failed (or the wrapper caught a driver crash)
/// it reads the run's logs, explains what went wrong in plain words, and
/// remembers the run so <see cref="SaveLogs"/> can zip its logs later, from the
/// notification or from the main window.
/// </summary>
public sealed class FailureLog
{
    private readonly AppLayout _layout;
    private readonly CrashDetector _detector;
    private readonly string _tempDir;
    private readonly GameFixService _service;

    public FailureLog(AppLayout layout, CrashDetector detector, string tempDir, GameFixService service)
    {
        _layout = layout;
        _detector = detector;
        _tempDir = tempDir;
        _service = service;
    }

    /// <summary>Diagnosis of the run, or null when there is nothing to report.</summary>
    public Diagnosis? Check(GameRun run, CrashVerdict verdict)
    {
        List<(string, string)> logs;
        try { logs = EvidenceFiles.ReadText(EvidenceFiles.For(_layout, _detector, _tempDir, run)); }
        catch (Exception ex)
        {
            AppLog.Warn("diagnose", $"{run.Game.Name}: could not collect logs; diagnosing from the exit code only", ex);
            logs = new();
        }

        var caughtThisRun = WrapperCaughtSince(run);
        if (!verdict.Crashed && !caughtThisRun) return null;
        // Only this run's wrapper notes count as "caught"; drop stale CAUGHT lines otherwise.
        if (!caughtThisRun) logs = logs.Select(l => (l.Item1, string.Join('\n', l.Item2.Split('\n').Where(x => !x.Contains("CAUGHT"))))).ToList();

        var d = Diagnoser.Diagnose(run.Game, run, verdict, logs);
        var st = _service.State.For(run.Game.AppId);
        st.LastFailure = new FailureRecord
        {
            StartUtc = run.StartUtc, EndUtc = run.EndUtc, ExitCode = run.ExitCode, Title = d.Title, Kind = d.Kind,
            Crashed = verdict.Crashed, WrapperSuspect = verdict.WrapperSuspect, Reason = verdict.Reason, Detail = verdict.Detail,
        };
        _service.SaveState();
        AppLog.Info("diagnose", $"{run.Game.Name}: {d.Kind}: {d.WhatHappened}");
        return d;
    }

    /// <summary>Zips the logs of the game's last failed run into <paramref name="outputDir"/>.</summary>
    public Outcome SaveLogs(GameInfo g, string outputDir, out string? zipPath)
    {
        zipPath = null;
        var outcome = new Outcome();
        var rec = _service.State.For(g.AppId).LastFailure;
        var run = rec == null
            ? new GameRun(g, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, null)   // no failure seen: still bundle what exists
            : new GameRun(g, rec.StartUtc, rec.EndUtc, rec.ExitCode);
        var verdict = rec == null
            ? CrashVerdict.Normal("no failed run recorded; logs saved on request")
            : new CrashVerdict(rec.Crashed, rec.WrapperSuspect, rec.Reason, rec.Detail);
        try
        {
            var logs = EvidenceFiles.ReadText(EvidenceFiles.For(_layout, _detector, _tempDir, run));
            var d = rec == null
                ? new Diagnosis(FailureKind.GameCrash, $"Logs for {g.Name}", "No failed run was recorded; these are the latest logs.",
                                "Send this file to whoever set up Game Fixer.", Array.Empty<Evidence>())
                : Diagnoser.Diagnose(g, run, verdict, logs);
            zipPath = GameLogBundle.Build(_layout, _detector, _tempDir, _service, run, verdict, d, outputDir);
        }
        catch (Exception ex)
        {
            outcome.Add(Problem.ReportFailed, g.Name, $"could not save the logs to {outputDir}", ex);
        }
        return outcome;
    }

    private bool WrapperCaughtSince(GameRun run)
    {
        if (run.Game.ExePath == null) return false;
        var marker = Path.Combine(_layout.WrapperLogDirFor(run.Game.ExePath), "wrapper-caught.marker");
        try { return File.Exists(marker) && File.GetLastWriteTimeUtc(marker) >= run.StartUtc; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

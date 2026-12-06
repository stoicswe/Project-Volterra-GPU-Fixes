using System.Diagnostics;
using GameFixer.Fixing;
using GameFixer.Platform;

namespace GameFixer.Windows;

/// <summary>
/// Tray helper started at login (GameFixer.exe --watch). Notices when any
/// installed Steam game starts and stops, asks <see cref="CrashDetector"/>
/// whether it failed, explains why with <see cref="FailureLog"/> and offers to
/// zip the logs (click the notification). For games with the fix on,
/// <see cref="GameFixService.HandleRun"/> also picks the response (stronger
/// fix, turn the wrapper off, or "not supported yet").
/// Every step is logged; a failure in one tick never stops the watcher.
/// [untested on the Dev Kit: exit codes seen through x64 emulation]
/// </summary>
public sealed class CrashWatcher : ApplicationContext
{
    public const string StopEventName = @"Local\GameFixer.Watcher.Stop";

    private sealed record Running(GameInfo Game, Process Process, DateTime StartUtc);

    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly GameFixService _service;
    private readonly CrashDetector _detector;
    private readonly FailureLog _failures;
    /// <summary>The game whose logs a click on the current notification saves.</summary>
    private GameInfo? _notifiedGame;
    private readonly EventWaitHandle _stop = new(false, EventResetMode.ManualReset, StopEventName);
    private readonly Dictionary<int, Running> _running = new();
    private DateTime _lastRefresh = DateTime.MinValue;
    private int _tickFailures;

    public CrashWatcher(AppLayout layout, ISystem system)
    {
        _service = new GameFixService(layout, system);
        _detector = new CrashDetector(layout, system, Path.GetTempPath(),
                                      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _failures = new FailureLog(layout, _detector, Path.GetTempPath(), _service);
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "Game Fixer is watching your games",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("Open Game Fixer", null, (_, _) => OpenWindow());
        _tray.DoubleClick += (_, _) => OpenWindow();
        _tray.BalloonTipClicked += (_, _) => SaveLogsForNotifiedGame();
        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        AppLog.Info("watcher", "started");
    }

    private static void OpenWindow()
    {
        try
        {
            if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLog.Warn("watcher", "could not open the window", ex); }
    }

    private void Tick()
    {
        if (_stop.WaitOne(0))
        {
            AppLog.Info("watcher", "stop requested");
            ExitThread();
            return;
        }
        try
        {
            if (DateTime.UtcNow - _lastRefresh > TimeSpan.FromMinutes(1))
            {
                _service.Reload();
                _service.Refresh();
                _lastRefresh = DateTime.UtcNow;
            }
            FindStartedGames();
            CheckExitedGames();
            _tickFailures = 0;
        }
        catch (Exception ex)
        {
            // Log the first few in a row, then stay quiet so the log doesn't fill up.
            if (++_tickFailures <= 3) AppLog.Error("watcher", "tick failed", ex);
        }
    }

    private void FindStartedGames()
    {
        // One process snapshot per tick, matched against every installed game,
        // so the watcher stays cheap with large libraries.
        var byName = new Dictionary<string, GameInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in _service.Games)
            if (g.ExePath != null) byName.TryAdd(Path.GetFileNameWithoutExtension(g.ExePath), g);
        foreach (var p in Process.GetProcesses())
        {
            if (_running.ContainsKey(p.Id) || !byName.TryGetValue(p.ProcessName, out var g)) { p.Dispose(); continue; }
            DateTime start;
            try { start = p.StartTime.ToUniversalTime(); }
            catch (Exception) { start = DateTime.UtcNow; }
            _running[p.Id] = new Running(g, p, start);
            AppLog.Info("watcher", $"{g.Name} started (pid {p.Id})");
        }
    }

    private void CheckExitedGames()
    {
        foreach (var (pid, r) in _running.ToList())
        {
            bool exited;
            try { exited = r.Process.HasExited; }
            catch (Exception) { exited = true; }
            if (!exited) continue;
            _running.Remove(pid);

            int? code = null;
            try { code = r.Process.ExitCode; }
            catch (Exception ex) { AppLog.Warn("watcher", $"{r.Game.Name}: exit code not available", ex); }
            r.Process.Dispose();

            _service.Reload();
            var run = new GameRun(r.Game, r.StartUtc, DateTime.UtcNow, code);
            var verdict = _detector.Evaluate(run);
            var diagnosis = _failures.Check(run, verdict);
            var fixOn = _service.State.For(r.Game.AppId).Enabled;
            var response = fixOn ? _service.HandleRun(r.Game, verdict) : null;
            if (diagnosis == null && response == null) continue;

            const string clickHint = "\n\nClick here to save the logs to your Desktop.";
            if (response != null)
                Notify(response.Title, (diagnosis != null ? diagnosis.WhatHappened + " " : "") + response.Message + clickHint, r.Game);
            else
                Notify(diagnosis!.Title, $"{diagnosis.WhatHappened} {diagnosis.WhatToTry}{clickHint}", r.Game);
            if (response?.NeedsSteamRestart == true)
            {
                var o = _service.ApplyLaunchOptions(new[] { r.Game });
                if (!o.Ok) Notify($"Couldn't finish the fix for {r.Game.Name}", o.UserSummary);
            }
        }
    }

    private void Notify(string title, string text, GameInfo? logsFor = null)
    {
        _notifiedGame = logsFor;
        _tray.BalloonTipTitle = title;
        // Windows cuts balloon text at about 255 characters; keep the click hint visible.
        const int max = 250;
        if (text.Length > max)
        {
            var hint = text.LastIndexOf("\n\nClick here", StringComparison.Ordinal);
            text = hint > 0 ? text[..Math.Max(0, max - (text.Length - hint) - 3)] + "..." + text[hint..] : text[..(max - 3)] + "...";
        }
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(10_000);
        AppLog.Info("watcher", $"notified: {title}: {text}");
    }

    private void SaveLogsForNotifiedGame()
    {
        var g = _notifiedGame;
        if (g == null) { OpenWindow(); return; }
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var o = _failures.SaveLogs(g, desktop, out var zip);
            if (!o.Ok || zip == null)
            {
                Notify("Couldn't save the logs", o.UserSummary);
                return;
            }
            Notify($"Saved the logs for {g.Name}", $"{Path.GetFileName(zip)} is on your Desktop. Send that one file to whoever set up Game Fixer.");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("watcher", $"saving logs for {g.Name} failed", ex);
            Notify("Couldn't save the logs", UserText.For(Problem.ReportFailed, g.Name));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}

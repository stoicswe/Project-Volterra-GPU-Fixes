using System.Diagnostics;
using System.Drawing;
using Microsoft.Win32.SafeHandles;
using System.Windows.Forms;
using GameFixer.Fixing;
using GameFixer.Platform;
using Microsoft.Toolkit.Uwp.Notifications;

namespace GameFixer.Windows;

/// <summary>
/// Tray helper started at login (GameFixer.exe --watch). Notices when any
/// installed Steam game starts and stops, asks <see cref="CrashDetector"/>
/// whether it failed, explains why with <see cref="FailureLog"/> and offers to
/// zip the logs (the notification's "Save the logs" button). Notifications are
/// native Windows 11 toasts, so they stay in the notification centre; if
/// toasts aren't available the old tray balloon is used instead. For games with the fix on,
/// <see cref="GameFixService.HandleRun"/> also picks the response (stronger
/// fix, turn the wrapper off, or "not supported yet").
/// Every step is logged; a failure in one tick never stops the watcher.
/// [untested on the Dev Kit: exit codes seen through x64 emulation]
/// </summary>
public sealed class CrashWatcher : ApplicationContext
{
    public const string StopEventName = @"Local\GameFixer.Watcher.Stop";

    /// <param name="Handle">Opened when the game was first seen, so its exit code stays readable.</param>
    private sealed record Running(GameInfo Game, Process Process, SafeProcessHandle? Handle, DateTime StartUtc);

    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly GameFixService _service;
    private readonly ISystem _system;
    private readonly CrashDetector _detector;
    private readonly FailureLog _failures;
    private readonly RunTracker _runs;
    private bool _checkedInterrupted;
    /// <summary>The game whose logs a click on the balloon fallback saves.</summary>
    private GameInfo? _notifiedGame;
    private readonly SynchronizationContext _ui;
    private readonly EventWaitHandle _stop = new(false, EventResetMode.ManualReset, StopEventName);
    private readonly Dictionary<int, Running> _running = new();
    private DateTime _lastRefresh = DateTime.MinValue;
    private int _tickFailures;

    public CrashWatcher(AppLayout layout, ISystem system)
    {
        _system = system;
        _service = new GameFixService(layout, system);
        _detector = new CrashDetector(layout, system, Path.GetTempPath(),
                                      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _failures = new FailureLog(layout, _detector, Path.GetTempPath(), _service);
        _runs = new RunTracker(layout);
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        // Toast buttons and clicks arrive on a worker thread; handle them on ours.
        ToastNotificationManagerCompat.OnActivated += e => _ui.Post(_ => OnToastActivated(e.Argument), null);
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
            if (!_checkedInterrupted)
            {
                _checkedInterrupted = true;
                CheckInterruptedRuns();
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
            var handle = NativeProcess.Open(p.Id, out var error);
            _running[p.Id] = new Running(g, p, handle, start);
            _runs.Started(new TrackedRun(g.AppId, p.Id, start, _service.State.For(g.AppId).Level));
            AppLog.Info("watcher", $"{g.Name} started (pid {p.Id})"
                                   + (handle == null ? $"; can't read its exit code later (error {error})" : ""));
        }
    }

    private void CheckExitedGames()
    {
        foreach (var (pid, r) in _running.ToList())
        {
            bool exited;
            try { exited = r.Handle != null ? NativeProcess.HasExited(r.Handle) : r.Process.HasExited; }
            catch (Exception) { exited = true; }
            if (!exited) continue;
            _running.Remove(pid);
            _runs.Ended(pid);

            int? code = null;
            try { code = r.Handle != null ? NativeProcess.ExitCode(r.Handle) : r.Process.ExitCode; }
            catch (Exception ex) { AppLog.Warn("watcher", $"{r.Game.Name}: exit code not available", ex); }
            r.Handle?.Dispose();
            r.Process.Dispose();
            AppLog.Info("watcher", $"{r.Game.Name} ended (pid {pid}, exit code {(code is int c ? $"0x{unchecked((uint)c):X8}" : "unknown")})");

            _service.Reload();
            var run = new GameRun(r.Game, r.StartUtc, DateTime.UtcNow, code);
            Respond(run, _detector.Evaluate(run));
        }
    }

    /// <summary>Games that were running when the watcher last stopped without
    /// seeing them end. If Windows restarted in between and the System log says it
    /// went down unexpectedly, the game took the PC with it: treat that as the most
    /// serious kind of crash. Games still running are picked up again as usual.</summary>
    private void CheckInterruptedRuns()
    {
        foreach (var t in _runs.Load())
        {
            var g = _service.Find(t.AppId);
            bool alive = false;
            try
            {
                using var p = Process.GetProcessById(t.Pid);
                alive = g?.ExePath != null && !p.HasExited
                        && string.Equals(p.ProcessName, Path.GetFileNameWithoutExtension(g.ExePath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { }  // gone
            if (alive) continue;
            _runs.Ended(t.Pid);
            if (g == null) continue;

            var verdict = _detector.EvaluateInterrupted(g, t);
            if (verdict == null)
            {
                AppLog.Info("watcher", $"{g.Name} (pid {t.Pid}) ended while the watcher wasn't running; Windows didn't restart, so nothing is known about it");
                continue;
            }
            AppLog.Info("watcher", $"{g.Name} (pid {t.Pid}) was running when Windows last went down: {verdict.Reason}");
            _service.Reload();
            Respond(new GameRun(g, t.StartUtc, BootOr(t.StartUtc), null), verdict);
        }
    }

    private DateTime BootOr(DateTime fallback) => _system.LastBootUtc ?? fallback;

    private void Respond(GameRun run, CrashVerdict verdict)
    {
        var game = run.Game;
        var diagnosis = _failures.Check(run, verdict);
        var fixOn = _service.State.For(game.AppId).Enabled;
        var response = fixOn ? _service.HandleRun(game, verdict) : null;
        if (diagnosis == null && response == null) return;

        if (response != null)
            Notify(response.Title, (diagnosis != null ? diagnosis.WhatHappened + " " : "") + response.Message, game);
        else
            Notify(diagnosis!.Title, $"{diagnosis.WhatHappened} {diagnosis.WhatToTry}", game);
        if (response?.NeedsSteamRestart == true)
        {
            var o = _service.ApplyLaunchOptions(new[] { game });
            if (!o.Ok) Notify($"Couldn't finish the fix for {game.Name}", o.UserSummary);
        }
    }

    private void Notify(string title, string text, GameInfo? logsFor = null)
    {
        _notifiedGame = logsFor;
        try
        {
            var toast = new ToastContentBuilder()
                .AddArgument("action", "open")
                .AddText(title)
                .AddText(text);
            if (logsFor != null)
                toast.AddButton(new ToastButton()
                        .SetContent("Save the logs")
                        .AddArgument("action", "savelogs")
                        .AddArgument("appid", logsFor.AppId))
                     .AddButton(new ToastButton()
                        .SetContent("Open Game Fixer")
                        .AddArgument("action", "open"));
            toast.Show();
            AppLog.Info("watcher", $"notified: {title}: {text}");
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn("watcher", "toast notification failed; using the tray balloon", ex);
        }
        ShowBalloon(title, logsFor != null ? text + "\n\nClick here to save the logs to your Desktop." : text);
    }

    private void ShowBalloon(string title, string text)
    {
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
        AppLog.Info("watcher", $"notified (balloon): {title}: {text}");
    }

    private void OnToastActivated(string argument)
    {
        try
        {
            var args = ToastArguments.Parse(argument);
            if (args.TryGetValue("action", out var action) && action == "savelogs"
                && args.TryGetValue("appid", out var id) && int.TryParse(id, out var appId)
                && _service.Games.FirstOrDefault(g => g.AppId == appId) is { } game)
            {
                SaveLogsFor(game);
                return;
            }
            OpenWindow();
        }
        catch (Exception ex) { AppLog.Error("watcher", "handling a notification click failed", ex); }
    }

    private void SaveLogsForNotifiedGame()
    {
        if (_notifiedGame is { } g) SaveLogsFor(g);
        else OpenWindow();
    }

    private void SaveLogsFor(GameInfo g)
    {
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

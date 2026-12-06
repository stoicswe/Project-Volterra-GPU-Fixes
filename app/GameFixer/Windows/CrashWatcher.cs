using System.Diagnostics;
using GameFixer.Fixing;
using GameFixer.Platform;

namespace GameFixer.Windows;

/// <summary>
/// Tray helper started at login (GameFixer.exe --watch). Notices when a fixed
/// game starts and stops, asks <see cref="CrashDetector"/> whether it crashed,
/// and lets <see cref="GameFixService.HandleRun"/> pick the response
/// (stronger fix, turn the wrapper off, or "not supported yet").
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
    private readonly EventWaitHandle _stop = new(false, EventResetMode.ManualReset, StopEventName);
    private readonly Dictionary<int, Running> _running = new();
    private DateTime _lastRefresh = DateTime.MinValue;
    private int _tickFailures;

    public CrashWatcher(AppLayout layout, ISystem system)
    {
        _service = new GameFixService(layout, system);
        _detector = new CrashDetector(layout, system, Path.GetTempPath(),
                                      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "Game Fixer is watching your games",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("Open Game Fixer", null, (_, _) => OpenWindow());
        _tray.DoubleClick += (_, _) => OpenWindow();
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
        foreach (var g in _service.Games)
        {
            if (g.ExePath == null || !_service.State.For(g.AppId).Enabled) continue;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(g.ExePath)))
            {
                if (_running.ContainsKey(p.Id)) { p.Dispose(); continue; }
                DateTime start;
                try { start = p.StartTime.ToUniversalTime(); }
                catch (Exception) { start = DateTime.UtcNow; }
                _running[p.Id] = new Running(g, p, start);
                AppLog.Info("watcher", $"{g.Name} started (pid {p.Id})");
            }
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
            var verdict = _detector.Evaluate(new GameRun(r.Game, r.StartUtc, DateTime.UtcNow, code));
            var response = _service.HandleRun(r.Game, verdict);
            if (response == null) continue;
            Notify(response.Title, response.Message);
            if (response.NeedsSteamRestart)
            {
                var o = _service.ApplyLaunchOptions(new[] { r.Game });
                if (!o.Ok) Notify($"Couldn't finish the fix for {r.Game.Name}", o.UserSummary);
            }
        }
    }

    private void Notify(string title, string text)
    {
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text.Length > 250 ? text[..247] + "..." : text;
        _tray.ShowBalloonTip(10_000);
        AppLog.Info("watcher", $"notified: {title}: {text}");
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

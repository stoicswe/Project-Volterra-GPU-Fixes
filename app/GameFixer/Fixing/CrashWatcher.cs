using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using GameFixer.Steam;

namespace GameFixer.Fixing;

/// <summary>
/// Tray helper started at login (GameFixer.exe --watch). Watches fixed games;
/// when one crashes it moves the game one step up its fix ladder (at most one
/// step per crash) and tells the user with a notification.
///
/// A crash is any of: the game exits with a Windows error code, Unity writes a
/// crash report or "Crash!!!" in Player.log, the wrapper logs a device-removed
/// event, or Windows logs a GPU reset (System log, source Display, event 4101).
/// [untested on the Dev Kit: exit codes seen through x64 emulation, and whether
/// a normal quit of every game exits with code 0]
/// </summary>
public sealed class CrashWatcher : ApplicationContext
{
    private sealed record Running(GameInfo Game, Process Process, DateTime StartUtc);

    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly GameFixService _service = new();
    private readonly Dictionary<int, Running> _running = new();
    private DateTime _lastRefresh = DateTime.MinValue;

    public CrashWatcher()
    {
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
    }

    private static void OpenWindow()
    {
        if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
    }

    private void Tick()
    {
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
        }
        catch (Exception ex)
        {
            AppLog.Write($"watcher tick: {ex}");
        }
    }

    private void FindStartedGames()
    {
        foreach (var g in _service.Games)
        {
            if (g.ExePath == null || !_service.State.For(g.AppId).Enabled) continue;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(g.ExePath)))
            {
                if (_running.ContainsKey(p.Id)) continue;
                DateTime start;
                try { start = p.StartTime.ToUniversalTime(); }
                catch (Exception) { start = DateTime.UtcNow; }
                _running[p.Id] = new Running(g, p, start);
                AppLog.Write($"watching {g.Name} (pid {p.Id})");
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

            var reason = CrashReason(r);
            AppLog.Write($"{r.Game.Name} exited: {reason ?? "normal"}");
            if (reason != null) OnCrash(r.Game, reason);
        }
    }

    private static string? CrashReason(Running r)
    {
        try
        {
            int code = r.Process.ExitCode;
            if ((uint)code >= 0xC0000000u) return $"exit code 0x{code:X8}";
        }
        catch (Exception) { /* exit code not available */ }

        var exeName = Path.GetFileNameWithoutExtension(r.Game.ExePath!);
        var marker = Path.Combine(AppPaths.WrapperLogsDir, exeName, "device-removed.marker");
        if (File.Exists(marker) && File.GetLastWriteTimeUtc(marker) >= r.StartUtc) return "GPU device removed";

        if (r.Game.UnityCompany != null && r.Game.UnityProduct != null)
        {
            var crashes = Path.Combine(Path.GetTempPath(), r.Game.UnityCompany, r.Game.UnityProduct, "Crashes");
            if (Directory.Exists(crashes) &&
                Directory.EnumerateDirectories(crashes).Any(d => Directory.GetCreationTimeUtc(d) >= r.StartUtc))
                return "Unity crash report";
            var log = Path.Combine(UnityLogDir(r.Game.UnityCompany, r.Game.UnityProduct), "Player.log");
            if (File.Exists(log) && File.GetLastWriteTimeUtc(log) >= r.StartUtc && TailContains(log, "Crash!!!"))
                return "Unity crash in Player.log";
        }

        if (GpuResetSince(r.StartUtc)) return "GPU reset (Windows event 4101)";
        return null;
    }

    public static string UnityLogDir(string company, string product) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", company, product);

    private static bool TailContains(string path, string text)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(Math.Max(0, fs.Length - 256 * 1024), SeekOrigin.Begin);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd().Contains(text, StringComparison.Ordinal);
    }

    public static bool GpuResetSince(DateTime sinceUtc)
    {
        try
        {
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Display'] and (EventID=4101) and TimeCreated[@SystemTime>='{sinceUtc:yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
            using var reader = new EventLogReader(q);
            using var ev = reader.ReadEvent();
            return ev != null;
        }
        catch (EventLogException) { return false; }
    }

    private void OnCrash(GameInfo g, string reason)
    {
        _service.Reload();
        var st = _service.State.For(g.AppId);
        if (!_service.State.AutoEscalate)
        {
            st.LastCrashUtc = DateTime.UtcNow;
            st.LastCrashReason = reason;
            _service.State.Save();
            Notify($"{g.Name} crashed", "Open Game Fixer and press \"Try a stronger fix\".");
            return;
        }
        if (!_service.Escalate(g, reason))
        {
            Notify($"{g.Name} still crashes", "This game isn't supported yet. Open Game Fixer and press \"Save a report\".");
            return;
        }
        if (_service.LaunchOptionsOutOfDate(g))
        {
            Notify($"Applying a stronger fix to {g.Name}", "Steam will close and reopen by itself. Then play again.");
            _service.WithSteamClosed(() => _service.SyncLaunchOptions(new[] { g }));
        }
        else
        {
            Notify($"Applied a stronger fix to {g.Name}", "Just start the game again from Steam.");
        }
    }

    private void Notify(string title, string text)
    {
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(10_000);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
        }
        base.Dispose(disposing);
    }
}

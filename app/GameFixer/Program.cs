using GameFixer.Fixing;
using GameFixer.Platform;
using GameFixer.UI;
using GameFixer.Windows;
using Microsoft.Toolkit.Uwp.Notifications;
using Forms = System.Windows.Forms;

namespace GameFixer;

/// <summary>
/// Entry point. Modes:
///   (no args)        open the Game Fixer window (WPF, Windows 11 Fluent look)
///   --watch          tray helper that watches games for crashes (started at login)
///   -ToastActivated  Windows started us from a notification: run the watcher, which handles it
///   --apply-system   [admin] restore point + GPU timeout registry keys (run by the installer)
///   --undo-system    [admin] put the GPU timeout keys back and remove our crash dump settings
///   --enable-dumps X [admin] Windows keeps crash dumps for game exe X (and more names after it)
///   --undo-all       remove every per-user change (run by the uninstaller)
/// Exit codes: 0 ok, 1 failed (details in gamefixer.log), 2 needs admin.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var layout = AppLayout.Default();
        AppLog.Configure(layout.AppLogFile);
        var mode = args.FirstOrDefault()?.ToLowerInvariant() ?? "";
        AppLog.Info("app", $"start '{mode}' version {typeof(Program).Assembly.GetName().Version}");
        var system = new WindowsSystem();

        // Last line of defence: log anything unexpected instead of vanishing.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("app", "unhandled exception", e.ExceptionObject as Exception);
        Forms.Application.ThreadException += (_, e) => AppLog.Error("app", "unhandled watcher exception", e.Exception);
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.CatchException);

        try
        {
            switch (mode)
            {
                case "--apply-system":
                    return ExitCode(new SystemTweaks(layout, system, new WindowsMachineRegistry()).Apply());
                case "--undo-system":
                {
                    var o = new SystemTweaks(layout, system, new WindowsMachineRegistry()).Undo();
                    o.Merge(new CrashDumps(layout, system, new WindowsMachineRegistry()).Undo());
                    return ExitCode(o);
                }
                case "--enable-dumps":
                    return ExitCode(new CrashDumps(layout, system, new WindowsMachineRegistry()).Enable(args.Skip(1)));
                case "--undo-all":
                    try { ToastNotificationManagerCompat.Uninstall(); }  // removes our notification registration
                    catch (Exception ex) { AppLog.Warn("app", "could not remove the notification registration", ex); }
                    return ExitCode(new GameFixService(layout, system).UndoEverything(restartSteam: false));
                case "--watch":
                case "-toastactivated":
                    using (var single = new Mutex(true, @"Local\GameFixer.Watcher", out bool first))
                    {
                        if (!first) return 0;  // already running
                        Forms.Application.EnableVisualStyles();
                        Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
                        Forms.Application.Run(new CrashWatcher(layout, system));
                    }
                    return 0;
                default:
                    using (var single = new Mutex(true, @"Local\GameFixer.Window", out bool first))
                    {
                        if (!first) return 0;
                        var app = new App();
                        app.InitializeComponent();
                        app.DispatcherUnhandledException += (_, e) =>
                        {
                            AppLog.Error("app", "unhandled UI exception", e.Exception);
                            e.Handled = true;
                            ShowError("Game Fixer ran into a problem. Press \"Save a report\" and send the file to whoever set this up.");
                        };
                        app.Run(new MainWindow(layout, system));
                    }
                    return 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("app", $"fatal in mode '{mode}'", ex);
            if (mode == "")
                ShowError("Game Fixer ran into a problem and has to close.\n\n" +
                          "Open it again and press \"Save a report\", then send the file to whoever set this up.");
            return 1;
        }
    }

    /// <summary>Plain system dialog: used when the Fluent UI itself may be what failed.</summary>
    private static void ShowError(string text) =>
        System.Windows.MessageBox.Show(text, "Game Fixer", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);

    private static int ExitCode(Outcome o)
    {
        foreach (var i in o.Issues) AppLog.Info("app", $"result: {i.Problem}: {i.Detail}");
        if (o.Has(Problem.NotAdmin)) return 2;
        return o.Ok ? 0 : 1;
    }
}

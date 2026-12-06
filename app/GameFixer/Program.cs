using GameFixer.Fixing;
using GameFixer.Platform;
using GameFixer.UI;
using GameFixer.Windows;

namespace GameFixer;

/// <summary>
/// Entry point. Modes:
///   (no args)        open the Game Fixer window
///   --watch          tray helper that watches games for crashes (started at login)
///   --apply-system   [admin] restore point + GPU timeout registry keys (run by the installer)
///   --undo-system    [admin] put the GPU timeout keys back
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
        Application.ThreadException += (_, e) =>
        {
            AppLog.Error("app", "unhandled UI exception", e.Exception);
            MessageBox.Show("Game Fixer ran into a problem. Press \"Save a report\" and send the file to whoever set this up.",
                            "Game Fixer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        try
        {
            switch (mode)
            {
                case "--apply-system":
                    return ExitCode(new SystemTweaks(layout, system, new WindowsMachineRegistry()).Apply());
                case "--undo-system":
                    return ExitCode(new SystemTweaks(layout, system, new WindowsMachineRegistry()).Undo());
                case "--undo-all":
                    return ExitCode(new GameFixService(layout, system).UndoEverything(restartSteam: false));
                case "--watch":
                    using (var single = new Mutex(true, @"Local\GameFixer.Watcher", out bool first))
                    {
                        if (!first) return 0;  // already running
                        ApplicationConfiguration.Initialize();
                        Application.Run(new CrashWatcher(layout, system));
                    }
                    return 0;
                default:
                    using (var single = new Mutex(true, @"Local\GameFixer.Window", out bool first))
                    {
                        if (!first) return 0;
                        ApplicationConfiguration.Initialize();
                        Application.Run(new MainForm(layout, system));
                    }
                    return 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("app", $"fatal in mode '{mode}'", ex);
            if (mode == "")
                MessageBox.Show("Game Fixer ran into a problem and has to close.\n\n" +
                                "Open it again and press \"Save a report\", then send the file to whoever set this up.",
                                "Game Fixer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int ExitCode(Outcome o)
    {
        foreach (var i in o.Issues) AppLog.Info("app", $"result: {i.Problem}: {i.Detail}");
        if (o.Has(Problem.NotAdmin)) return 2;
        return o.Ok ? 0 : 1;
    }
}

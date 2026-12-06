using GameFixer.Fixing;
using GameFixer.UI;

namespace GameFixer;

/// <summary>
/// Entry point. Modes:
///   (no args)        open the Game Fixer window
///   --watch          tray helper that watches games for crashes (started at login)
///   --apply-system   [admin] restore point + GPU timeout registry keys (run by the installer)
///   --undo-system    [admin] put the GPU timeout keys back
///   --undo-all       remove every per-user change (run by the uninstaller)
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var mode = args.FirstOrDefault()?.ToLowerInvariant() ?? "";
        AppLog.Write($"start {mode}");
        try
        {
            switch (mode)
            {
                case "--apply-system":
                    return SystemTweaks.Apply() ? 0 : 1;
                case "--undo-system":
                    return SystemTweaks.Undo() ? 0 : 1;
                case "--undo-all":
                    new GameFixService().UndoEverything(restartSteam: false);
                    return 0;
                case "--watch":
                    using (var single = new Mutex(true, @"Local\GameFixer.Watcher", out bool first))
                    {
                        if (!first) return 0;  // already running
                        Application.Run(new CrashWatcher());
                    }
                    return 0;
                default:
                    using (var single = new Mutex(true, @"Local\GameFixer.Window", out bool first))
                    {
                        if (!first) return 0;
                        Application.Run(new MainForm());
                    }
                    return 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"fatal: {ex}");
            if (mode == "" )
                MessageBox.Show("Game Fixer ran into a problem and has to close.\n\n" +
                                "Use \"Save a report\" next time and send the file to whoever set this up.",
                                "Game Fixer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

using System.Diagnostics;
using System.Windows;
using GameFixer.Fixing;
using GameFixer.Platform;
using GameFixer.Windows;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GameFixer.UI;

/// <summary>
/// The only window. One card per game with a "Fix this game" switch, plus
/// "Undo everything" and "Save a report". Windows 11 look (Mica, Fluent
/// controls, light/dark from Windows) via WPF-UI. Written for someone who
/// should never need to know what a DLL or a registry key is.
/// </summary>
public partial class MainWindow : FluentWindow
{
    private readonly GameFixService _service;
    private readonly AppLayout _layout;
    private readonly ISystem _system;
    private readonly SystemTweaks _tweaks;
    private readonly CrashDumps _dumps;
    private readonly CrashDetector _detector;
    private bool _busy;

    public MainWindow(AppLayout layout, ISystem system)
    {
        _layout = layout;
        _system = system;
        _service = new GameFixService(layout, system);
        _tweaks = new SystemTweaks(layout, system, new WindowsMachineRegistry());
        _dumps = new CrashDumps(layout, system, new WindowsMachineRegistry());
        _detector = new CrashDetector(layout, system, Path.GetTempPath(),
                                      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        ApplyWindowsTheme();
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            // Keeps light/dark, accent colour and Mica in step if the player changes them in Settings.
            SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            await RunBusy("Looking for your games...", FirstLoad);
        };
    }

    /// <summary>Light or dark like the rest of Windows ("Choose your mode" in Settings).</summary>
    private static void ApplyWindowsTheme()
    {
        bool light = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            light = key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch (Exception ex) { AppLog.Warn("ui", "could not read the Windows theme; using light", ex); }
        ApplicationThemeManager.Apply(light ? ApplicationTheme.Light : ApplicationTheme.Dark, WindowBackdropType.Mica, true);
    }

    // ------------------------------------------------------------ actions --

    private Outcome FirstLoad()
    {
        var (outcome, needSteam) = _service.Refresh();
        if (needSteam.Count > 0) outcome.Merge(ApplyLaunchOptions(needSteam));
        return outcome;
    }

    /// <summary>Runs on a worker thread: asks on the UI thread, waits for the answer.</summary>
    private bool AskFromWorker(string text, string yes) =>
        Dispatcher.InvokeAsync(() => Dialogs.AskAsync(this, text, yes)).Task.Unwrap().GetAwaiter().GetResult();

    /// <summary>Launch options only change with Steam closed; explain before closing it.</summary>
    private Outcome ApplyLaunchOptions(List<GameInfo> games)
    {
        if (_system.IsSteamRunning())
        {
            var names = string.Join(", ", games.Select(g => g.Name));
            if (!AskFromWorker($"To finish fixing {names}, Steam needs to close and reopen. This takes a few seconds.\n\nDo it now?",
                               "Restart Steam"))
            {
                AppLog.Info("ui", "player postponed the Steam restart");
                return Outcome.Success();
            }
        }
        return _service.ApplyLaunchOptions(games);
    }

    private static GameRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as GameRow;

    private async void OnToggleClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || sender is not ToggleSwitch toggle) return;
        bool on = toggle.IsChecked == true;
        if (_busy) { toggle.IsChecked = !on; return; }
        var g = row.Game;
        await RunBusy(on ? $"Fixing {g.Name}..." : $"Putting {g.Name} back...", () =>
        {
            var o = on ? _service.Enable(g, Math.Max(1, _service.State.For(g.AppId).Level), byUser: true)
                       : _service.Disable(g, byUser: true);
            if (_service.LaunchOptionsOutOfDate(g)) o.Merge(ApplyLaunchOptions(new() { g }));
            return o;
        });
        if (on && _service.State.For(g.AppId).Enabled) await OfferCrashDumps(g);
    }

    /// <summary>Asks once per game (when the player turns its fix on) whether Windows
    /// may keep crash dumps for it, which "Save the logs" then includes.</summary>
    private async Task OfferCrashDumps(GameInfo g)
    {
        if (g.ExePath is not { } exe || _dumps.IsOn(exe)) return;
        if (!await Dialogs.AskAsync(this,
                $"Should Windows keep crash details for {g.Name}?\n\n" +
                "If the game crashes, Windows saves a small file that \"Save the logs\" adds to the zip. " +
                "That helps find a fix. Windows will ask for permission once. \"Undo everything\" turns it off again.",
                "Keep crash details", "Not now"))
        {
            AppLog.Info("ui", $"player declined crash dumps for {g.Name}");
            return;
        }
        var code = WindowsSystem.RunElevated($"--enable-dumps \"{Path.GetFileName(exe)}\"");
        AppLog.Info("ui", $"crash dumps for {g.Name}: {(code == null ? "permission not given" : $"exit code {code}")}");
        if (code is int c && c != 0) ShowProblem("Couldn't turn on crash details", UserText.For(Problem.RegistryError, g.Name), InfoBarSeverity.Warning);
    }

    private async void OnStrongerClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || _busy) return;
        var g = row.Game;
        await RunBusy($"Trying a stronger fix for {g.Name}...", () =>
        {
            var o = _service.Escalate(g, "player asked for a stronger fix", byUser: true);
            if (_service.LaunchOptionsOutOfDate(g)) o.Merge(ApplyLaunchOptions(new() { g }));
            return o;
        });
    }

    private async void OnGentlerClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || _busy) return;
        var g = row.Game;
        await RunBusy($"Switching {g.Name} to a gentler fix...", () =>
        {
            var o = _service.StepDown(g);
            if (_service.LaunchOptionsOutOfDate(g)) o.Merge(ApplyLaunchOptions(new() { g }));
            return o;
        });
    }

    private async void OnSaveLogsClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || _busy) return;
        var g = row.Game;
        string? path = null;
        var failures = new FailureLog(_layout, _detector, Path.GetTempPath(), _service);
        await RunBusy($"Saving the logs for {g.Name}...", () =>
            failures.SaveLogs(g, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), out path));
        if (path != null) await ShowSaved(path, "Send that one file to whoever set up Game Fixer.");
    }

    private async void OnGpuClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await Dialogs.AskAsync(this,
                "An earlier version of Game Fixer gave the graphics chip more time before Windows resets it. " +
                "That makes freezes last longer, so this puts the normal setting back. " +
                "Windows will ask for permission, and the PC needs a restart afterwards.\n\nContinue?"))
            return;
        var code = WindowsSystem.RunElevated("--undo-system");
        await Dialogs.TellAsync(this, code switch
        {
            0 => "Done. Restart the PC when you're ready.",
            null => "Nothing was changed, because Windows permission wasn't given.",
            _ => UserText.For(Problem.RegistryError, ""),
        });
        RefreshRows();
    }

    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await Dialogs.AskAsync(this,
                "This removes every change Game Fixer made and puts your games back the way they were.\n\nContinue?",
                "Undo everything"))
            return;
        Outcome result = new();
        await RunBusy("Undoing everything...", () => result = _service.UndoEverything(restartSteam: true), showProblems: false);
        bool systemUndone = (!_tweaks.IsApplied() && !_dumps.AnyOurs) || WindowsSystem.RunElevated("--undo-system") == 0;
        if (!systemUndone) result.Add(Problem.UndoIncomplete, "", "GPU timeout values not restored (elevation refused or failed)");
        await Dialogs.TellAsync(this, result.Ok ? "Everything is back the way it was. Restart the PC to finish." : result.UserSummary);
    }

    private async void OnReportClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string? path = null;
        await RunBusy("Saving a report...", () =>
        {
            try
            {
                path = ReportBuilder.Build(_service, _layout, _tweaks, _detector, _system,
                                           Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                return Outcome.Success();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new Outcome().Add(Problem.ReportFailed, "", "could not write the report zip", ex);
            }
        });
        if (path != null) await ShowSaved(path, "Send that file to whoever set up Game Fixer.");
    }

    private async Task ShowSaved(string path, string what)
    {
        await Dialogs.TellAsync(this, $"Saved to your Desktop as {Path.GetFileName(path)}.\n{what}");
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Warn("ui", "could not open Explorer", ex); }
    }

    /// <summary>Runs work off the UI thread, then shows the player any problems in plain words.</summary>
    private async Task RunBusy(string message, Func<Outcome> work, bool showProblems = true)
    {
        _busy = true;
        Cursor = System.Windows.Input.Cursors.AppStarting;
        Status.Text = message;
        Busy.Visibility = Visibility.Visible;
        Problems.IsOpen = false;
        SetButtonsEnabled(false);
        Outcome? outcome = null;
        try { outcome = await Task.Run(work); }
        catch (Exception ex)
        {
            AppLog.Error("ui", $"'{message}' failed unexpectedly", ex);
            ShowProblem("Something went wrong", "Press \"Save a report\" and send it to whoever set up Game Fixer.", InfoBarSeverity.Error);
        }
        finally
        {
            _busy = false;
            Cursor = null;
            Busy.Visibility = Visibility.Collapsed;
            SetButtonsEnabled(true);
            RefreshRows();
        }
        // "Steam isn't installed" is already shown in place of the game list.
        if (showProblems && outcome != null && outcome.Issues.Any(i => i.Problem != Problem.SteamNotFound))
            ShowProblem(outcome.Ok ? "Done, with a note" : "Something didn't work", outcome.UserSummary,
                        outcome.Ok ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
    }

    private void ShowProblem(string title, string message, InfoBarSeverity severity)
    {
        Problems.Title = title;
        Problems.Message = message;
        Problems.Severity = severity;
        Problems.IsOpen = true;
    }

    private void SetButtonsEnabled(bool on)
    {
        UndoButton.IsEnabled = ReportButton.IsEnabled = GpuButton.IsEnabled = GameList.IsEnabled = on;
    }

    // --------------------------------------------------------------- rows --

    private void RefreshRows()
    {
        _service.Reload();  // games list is kept; state may have been changed by the watcher
        EmptyText.Visibility = Visibility.Collapsed;
        if (_service.SteamDir == null)
        {
            EmptyText.Text = "Steam isn't installed on this PC, so there are no games to fix yet.";
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (_service.Games.Count == 0)
        {
            EmptyText.Text = "No Steam games found.";
            EmptyText.Visibility = Visibility.Visible;
        }
        GameList.ItemsSource = _service.Games.Where(g => g.ExePath != null).Select(MakeRow).ToList();

        GpuButton.Visibility = _tweaks.IsApplied() ? Visibility.Visible : Visibility.Collapsed;
        var crashed = _service.Games.Count(g => _service.State.For(g.AppId).Unsupported);
        Status.Text = crashed > 0 ? $"{crashed} game(s) still crash after every fix. Press \"Save a report\"." : "";
    }

    private GameRow MakeRow(GameInfo g)
    {
        var st = _service.State.For(g.AppId);
        return new GameRow
        {
            Game = g,
            Name = g.Name,
            Detail = _service.Describe(g),
            LastProblem = st.LastFailure is { } last ? $"Last problem ({last.EndUtc.ToLocalTime():g}): {last.Title}" : null,
            Enabled = st.Enabled,
            CanStronger = st.Enabled && !st.Unsupported && st.Level < _service.ProfileFor(g).MaxLevel,
            CanGentler = st.Enabled && st.Level > 1,
        };
    }
}

using System.Diagnostics;
using GameFixer.Fixing;
using GameFixer.Platform;
using GameFixer.Windows;

namespace GameFixer.UI;

/// <summary>
/// The only window. One row per game with a "Fix this game" switch, plus
/// "Undo everything" and "Save a report". Written for someone who should
/// never need to know what a DLL or a registry key is.
/// </summary>
public sealed class MainForm : Form
{
    private readonly GameFixService _service;
    private readonly AppLayout _layout;
    private readonly ISystem _system;
    private readonly SystemTweaks _tweaks;
    private readonly CrashDetector _detector;
    private readonly FlowLayoutPanel _list;
    private readonly Label _status;
    private readonly Button _undoButton, _reportButton, _gpuButton;
    private bool _busy;

    public MainForm(AppLayout layout, ISystem system)
    {
        _layout = layout;
        _system = system;
        _service = new GameFixService(layout, system);
        _tweaks = new SystemTweaks(layout, system, new WindowsMachineRegistry());
        _detector = new CrashDetector(layout, system, Path.GetTempPath(),
                                      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Text = "Game Fixer";
        Font = new Font("Segoe UI", 12f);
        ClientSize = new Size(820, 640);
        MinimumSize = new Size(640, 480);
        StartPosition = FormStartPosition.CenterScreen;

        var title = new Label
        {
            Text = "Game Fixer",
            Font = new Font("Segoe UI Semibold", 22f),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        var subtitle = new Label
        {
            Text = "Turn on \"Fix this game\", then play from Steam like always. " +
                   "If a game still crashes, Game Fixer tries a stronger fix by itself.",
            AutoSize = true,
            MaximumSize = new Size(760, 0),
            Margin = new Padding(0, 0, 0, 12),
        };

        _list = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
        };
        _list.Resize += (_, _) => { foreach (Control c in _list.Controls) c.Width = _list.ClientSize.Width - 8; };

        _status = new Label { AutoSize = true, MaximumSize = new Size(760, 0), Margin = new Padding(0, 8, 0, 8) };

        _gpuButton = MakeButton("Turn on GPU timeout fix", OnGpuFix);
        _reportButton = MakeButton("Save a report", OnReport);
        _undoButton = MakeButton("Undo everything", OnUndo);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        // GPU timeout keys are no longer offered: longer timeouts lengthen freezes
        // without preventing them. The button only appears to put back values an
        // earlier version changed (see SystemTweaks).
        _gpuButton.Text = "Put GPU timeout back to normal";
        buttons.Controls.AddRange(new Control[] { _gpuButton, _reportButton, _undoButton });

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1 };
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(title);
        grid.Controls.Add(subtitle);
        grid.Controls.Add(_list);
        grid.Controls.Add(_status);
        grid.Controls.Add(buttons);
        Controls.Add(grid);

        Shown += async (_, _) => await RunBusy("Looking for your games...", FirstLoad);
    }

    private static Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(10, 4, 10, 4), Margin = new Padding(0, 0, 10, 0) };
        b.Click += onClick;
        return b;
    }

    // ------------------------------------------------------------ actions --

    private Outcome FirstLoad()
    {
        var (outcome, needSteam) = _service.Refresh();
        if (needSteam.Count > 0) outcome.Merge(ApplyLaunchOptions(needSteam));
        return outcome;
    }

    /// <summary>Launch options only change with Steam closed; explain before closing it.</summary>
    private Outcome ApplyLaunchOptions(List<GameInfo> games)
    {
        if (_system.IsSteamRunning())
        {
            var names = string.Join(", ", games.Select(g => g.Name));
            var answer = (DialogResult)Invoke(() => MessageBox.Show(this,
                $"To finish fixing {names}, Steam needs to close and reopen. This takes a few seconds.\n\nDo it now?",
                "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Information));
            if (answer != DialogResult.OK)
            {
                AppLog.Info("ui", "player postponed the Steam restart");
                return Outcome.Success();
            }
        }
        return _service.ApplyLaunchOptions(games);
    }

    private async void OnToggle(GameInfo g, bool on)
    {
        if (_busy) return;
        await RunBusy(on ? $"Fixing {g.Name}..." : $"Putting {g.Name} back...", () =>
        {
            var o = on ? _service.Enable(g, Math.Max(1, _service.State.For(g.AppId).Level), byUser: true)
                       : _service.Disable(g, byUser: true);
            if (_service.LaunchOptionsOutOfDate(g)) o.Merge(ApplyLaunchOptions(new() { g }));
            return o;
        });
    }

    private async void OnStronger(GameInfo g)
    {
        await RunBusy($"Trying a stronger fix for {g.Name}...", () =>
        {
            var o = _service.Escalate(g, "player asked for a stronger fix");
            if (_service.LaunchOptionsOutOfDate(g)) o.Merge(ApplyLaunchOptions(new() { g }));
            return o;
        });
    }

    private void OnGpuFix(object? sender, EventArgs e)
    {
        var ok = MessageBox.Show(this,
            "An earlier version of Game Fixer gave the graphics chip more time before Windows resets it. " +
            "That makes freezes last longer, so this puts the normal setting back. " +
            "Windows will ask for permission, and the PC needs a restart afterwards.\n\nContinue?",
            "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (ok != DialogResult.OK) return;
        var code = WindowsSystem.RunElevated("--undo-system");
        var text = code switch
        {
            0 => "Done. Restart the PC when you're ready.",
            null => "Nothing was changed, because Windows permission wasn't given.",
            _ => UserText.For(Problem.RegistryError, ""),
        };
        MessageBox.Show(this, text, "Game Fixer");
        RefreshRows();
    }

    private async void OnUndo(object? sender, EventArgs e)
    {
        var ok = MessageBox.Show(this,
            "This removes every change Game Fixer made and puts your games back the way they were.\n\nContinue?",
            "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (ok != DialogResult.OK) return;
        Outcome result = new();
        await RunBusy("Undoing everything...", () => result = _service.UndoEverything(restartSteam: true), showProblems: false);
        bool systemUndone = !_tweaks.IsApplied() || WindowsSystem.RunElevated("--undo-system") == 0;
        if (!systemUndone) result.Add(Problem.UndoIncomplete, "", "GPU timeout values not restored (elevation refused or failed)");
        MessageBox.Show(this,
            result.Ok ? "Everything is back the way it was. Restart the PC to finish." : result.UserSummary,
            "Game Fixer");
    }

    private async void OnReport(object? sender, EventArgs e)
    {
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
        if (path == null) return;
        MessageBox.Show(this, $"Saved to your Desktop as {Path.GetFileName(path)}.\nSend that file to whoever set up Game Fixer.", "Game Fixer");
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Warn("ui", "could not open Explorer", ex); }
    }

    private async void OnSaveLogs(GameInfo g)
    {
        string? path = null;
        var failures = new FailureLog(_layout, _detector, Path.GetTempPath(), _service);
        await RunBusy($"Saving the logs for {g.Name}...", () =>
            failures.SaveLogs(g, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), out path));
        if (path == null) return;
        MessageBox.Show(this, $"Saved to your Desktop as {Path.GetFileName(path)}.\nSend that one file to whoever set up Game Fixer.", "Game Fixer");
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Warn("ui", "could not open Explorer", ex); }
    }

    /// <summary>Runs work off the UI thread, then shows the player any problems in plain words.</summary>
    private async Task RunBusy(string message, Func<Outcome> work, bool showProblems = true)
    {
        _busy = true;
        UseWaitCursor = true;
        _status.Text = message;
        SetButtonsEnabled(false);
        Outcome? outcome = null;
        try { outcome = await Task.Run(work); }
        catch (Exception ex)
        {
            AppLog.Error("ui", $"'{message}' failed unexpectedly", ex);
            MessageBox.Show(this, "Something went wrong. Press \"Save a report\" and send it to whoever set up Game Fixer.", "Game Fixer");
        }
        finally
        {
            _busy = false;
            UseWaitCursor = false;
            SetButtonsEnabled(true);
            RefreshRows();
        }
        if (showProblems && outcome != null && outcome.Issues.Count > 0)
            MessageBox.Show(this, outcome.UserSummary, "Game Fixer",
                            MessageBoxButtons.OK, outcome.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void SetButtonsEnabled(bool on)
    {
        _undoButton.Enabled = _reportButton.Enabled = _gpuButton.Enabled = on;
        foreach (Control c in _list.Controls) c.Enabled = on;
    }

    // --------------------------------------------------------------- rows --

    private void RefreshRows()
    {
        _service.Reload();  // games list is kept; state may have been changed by the watcher
        _list.SuspendLayout();
        _list.Controls.Clear();
        if (_service.SteamDir == null)
            _list.Controls.Add(new Label { Text = "Steam isn't installed on this PC, so there are no games to fix yet.", AutoSize = true });
        else if (_service.Games.Count == 0)
            _list.Controls.Add(new Label { Text = "No Steam games found.", AutoSize = true });
        foreach (var g in _service.Games.Where(g => g.ExePath != null)) _list.Controls.Add(MakeRow(g));
        _list.ResumeLayout();

        _gpuButton.Visible = _tweaks.IsApplied();
        var crashed = _service.Games.Count(g => _service.State.For(g.AppId).Unsupported);
        _status.Text = crashed > 0
            ? $"{crashed} game(s) still crash after every fix. Press \"Save a report\"."
            : "";
    }

    private Control MakeRow(GameInfo g)
    {
        var st = _service.State.For(g.AppId);
        var row = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            Width = _list.ClientSize.Width - 8,
            Padding = new Padding(8),
            Margin = new Padding(0, 0, 0, 6),
            BackColor = SystemColors.ControlLightLight,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var name = new Label { Text = g.Name, Font = new Font(Font.FontFamily, 13f, FontStyle.Bold), AutoSize = true };
        var detail = new Label { Text = _service.Describe(g), AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
        var text = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        text.Controls.Add(name);
        text.Controls.Add(detail);
        if (st.LastFailure is { } last)
            text.Controls.Add(new Label
            {
                Text = $"Last problem ({last.EndUtc.ToLocalTime():g}): {last.Title}",
                AutoSize = true,
                ForeColor = Color.Firebrick,
                MaximumSize = new Size(560, 0),
            });

        var toggle = new CheckBox { Text = "Fix this game", Checked = st.Enabled, AutoSize = true, Margin = new Padding(8, 6, 8, 0) };
        toggle.CheckedChanged += (_, _) => OnToggle(g, toggle.Checked);
        var right = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        right.Controls.Add(toggle);
        if (st.LastFailure != null)
        {
            var logs = new Button { Text = "Save the logs", AutoSize = true };
            logs.Click += (_, _) => OnSaveLogs(g);
            right.Controls.Add(logs);
        }
        if (st.Enabled && !st.Unsupported && st.Level < _service.ProfileFor(g).MaxLevel)
        {
            var stronger = new Button { Text = "Try a stronger fix", AutoSize = true };
            stronger.Click += (_, _) => OnStronger(g);
            right.Controls.Add(stronger);
        }

        row.Controls.Add(text, 0, 0);
        row.Controls.Add(right, 1, 0);
        return row;
    }
}

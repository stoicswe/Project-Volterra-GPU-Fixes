using System.Diagnostics;
using GameFixer.Fixing;

namespace GameFixer.UI;

/// <summary>
/// The only window. One row per game with a "Fix this game" switch, plus
/// "Undo everything" and "Save a report". Written for someone who should
/// never need to know what a DLL or a registry key is.
/// </summary>
public sealed class MainForm : Form
{
    private readonly GameFixService _service = new();
    private readonly FlowLayoutPanel _list;
    private readonly Label _status;
    private readonly Button _undoButton, _reportButton, _gpuButton;
    private bool _busy;

    public MainForm()
    {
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
        buttons.Controls.AddRange(new Control[] { _gpuButton, _reportButton, _undoButton });

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(title);
        layout.Controls.Add(subtitle);
        layout.Controls.Add(_list);
        layout.Controls.Add(_status);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        Shown += async (_, _) => await RunBusy("Looking for your games...", FirstLoad);
    }

    private static Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(10, 4, 10, 4), Margin = new Padding(0, 0, 10, 0) };
        b.Click += onClick;
        return b;
    }

    // ------------------------------------------------------------ actions --

    private void FirstLoad()
    {
        var needSteam = _service.Refresh();
        if (needSteam.Count > 0) ApplyLaunchOptions(needSteam);
    }

    /// <summary>Launch options only change with Steam closed; explain before closing it.</summary>
    private void ApplyLaunchOptions(List<GameInfo> games)
    {
        if (Steam.SteamLibrary.IsSteamRunning())
        {
            var names = string.Join(", ", games.Select(g => g.Name));
            var answer = (DialogResult)Invoke(() => MessageBox.Show(this,
                $"To finish fixing {names}, Steam needs to close and reopen. This takes a few seconds.\n\nDo it now?",
                "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Information));
            if (answer != DialogResult.OK) return;
        }
        if (!_service.WithSteamClosed(() => _service.SyncLaunchOptions(games)))
            Invoke(() => MessageBox.Show(this, "Steam didn't close, so the fix isn't finished. Close Steam yourself and open Game Fixer again.",
                                         "Game Fixer", MessageBoxButtons.OK, MessageBoxIcon.Warning));
    }

    private async void OnToggle(GameInfo g, bool on)
    {
        if (_busy) return;
        await RunBusy(on ? $"Fixing {g.Name}..." : $"Putting {g.Name} back...", () =>
        {
            if (on) _service.Enable(g, Math.Max(1, _service.State.For(g.AppId).Level), byUser: true);
            else _service.Disable(g, byUser: true);
            if (_service.LaunchOptionsOutOfDate(g)) ApplyLaunchOptions(new() { g });
        });
    }

    private async void OnStronger(GameInfo g)
    {
        await RunBusy($"Trying a stronger fix for {g.Name}...", () =>
        {
            _service.Escalate(g, "user asked for a stronger fix");
            if (_service.LaunchOptionsOutOfDate(g)) ApplyLaunchOptions(new() { g });
        });
    }

    private void OnGpuFix(object? sender, EventArgs e)
    {
        var ok = MessageBox.Show(this,
            "This gives the graphics chip more time before Windows resets it, which stops some games from crashing. " +
            "Windows will ask for permission, and the PC needs a restart afterwards.\n\nContinue?",
            "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (ok != DialogResult.OK) return;
        if (SystemTweaks.RunElevated("--apply-system"))
            MessageBox.Show(this, "Done. Restart the PC when you're ready.", "Game Fixer");
        RefreshRows();
    }

    private async void OnUndo(object? sender, EventArgs e)
    {
        var ok = MessageBox.Show(this,
            "This removes every change Game Fixer made and puts your games back the way they were.\n\nContinue?",
            "Game Fixer", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (ok != DialogResult.OK) return;
        int failures = 0;
        await RunBusy("Undoing everything...", () => failures = _service.UndoEverything(restartSteam: true));
        bool systemUndone = !SystemTweaks.IsApplied() || SystemTweaks.RunElevated("--undo-system");
        MessageBox.Show(this,
            failures == 0 && systemUndone
                ? "Everything is back the way it was." + (systemUndone ? " Restart the PC to finish." : "")
                : "Most changes were undone, but a few could not be. Close all games and press \"Undo everything\" again.",
            "Game Fixer");
    }

    private async void OnReport(object? sender, EventArgs e)
    {
        string path = "";
        await RunBusy("Saving a report...", () => path = ReportBuilder.Build(_service));
        MessageBox.Show(this, $"Saved to your Desktop as {Path.GetFileName(path)}.\nSend that file to whoever set up Game Fixer.", "Game Fixer");
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    private async Task RunBusy(string message, Action work)
    {
        _busy = true;
        UseWaitCursor = true;
        _status.Text = message;
        SetButtonsEnabled(false);
        try { await Task.Run(work); }
        catch (Exception ex)
        {
            AppLog.Write($"UI action failed: {ex}");
            MessageBox.Show(this, "Something went wrong. Press \"Save a report\" and send it to whoever set up Game Fixer.", "Game Fixer");
        }
        finally
        {
            _busy = false;
            UseWaitCursor = false;
            SetButtonsEnabled(true);
            RefreshRows();
        }
    }

    private void SetButtonsEnabled(bool on)
    {
        _undoButton.Enabled = _reportButton.Enabled = _gpuButton.Enabled = on;
        foreach (Control c in _list.Controls) c.Enabled = on;
    }

    // --------------------------------------------------------------- rows --

    private void RefreshRows()
    {
        _service.Reload();
        _list.SuspendLayout();
        _list.Controls.Clear();
        if (_service.SteamDir == null)
            _list.Controls.Add(new Label { Text = "Steam isn't installed on this PC, so there are no games to fix yet.", AutoSize = true });
        else if (_service.Games.Count == 0)
            _list.Controls.Add(new Label { Text = "No Steam games found.", AutoSize = true });
        foreach (var g in _service.Games.Where(g => g.ExePath != null)) _list.Controls.Add(MakeRow(g));
        _list.ResumeLayout();

        _gpuButton.Visible = !SystemTweaks.IsApplied();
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

        var toggle = new CheckBox { Text = "Fix this game", Checked = st.Enabled, AutoSize = true, Margin = new Padding(8, 6, 8, 0) };
        toggle.CheckedChanged += (_, _) => OnToggle(g, toggle.Checked);
        var right = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        right.Controls.Add(toggle);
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

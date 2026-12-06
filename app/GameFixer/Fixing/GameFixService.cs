using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using GameFixer.Steam;

namespace GameFixer.Fixing;

/// <summary>
/// Everything behind the "Fix this game" switch: wrapper files, gpuwrap.json,
/// Steam launch options, escalation, and undo. Not thread-safe; the UI and the
/// watcher each use their own instance and reload state before acting.
/// </summary>
public sealed class GameFixService
{
    public AppState State { get; private set; } = AppState.Load();
    public ChangeJournal Journal { get; private set; } = new(AppPaths.UserJournalFile);
    public ProfileStore Profiles { get; } = new(AppPaths.ProfilesDir);
    public List<GameInfo> Games { get; private set; } = new();
    public string? SteamDir { get; private set; } = SteamLibrary.FindSteamDir();

    private const string RunValueName = "GameFixerWatcher";

    /// <summary>Re-reads state and journal (the other process may have changed them).</summary>
    public void Reload()
    {
        State = AppState.Load();
        Journal = new ChangeJournal(AppPaths.UserJournalFile);
    }

    /// <summary>Finds games, switches known ones on the first time they are seen,
    /// and re-copies wrapper files a game update may have removed.
    /// Returns games that need launch-option changes (Steam restart).</summary>
    public List<GameInfo> Refresh()
    {
        Games = new();
        if (SteamDir == null) return new();
        foreach (var (id, name, dir) in SteamLibrary.InstalledGames(SteamDir))
        {
            var g = new GameInfo { AppId = id, Name = name, InstallDir = dir };
            GameInspector.Inspect(g);
            Games.Add(g);
        }

        var needSteam = new List<GameInfo>();
        foreach (var g in Games)
        {
            bool known = State.Games.ContainsKey(g.AppId);
            var st = State.For(g.AppId);
            if (!known && State.AutoEnableKnownGames && Profiles.HasOwnProfile(g.AppId))
            {
                st.Enabled = true;
                st.Level = 1;
                AppLog.Write($"auto-enabled known game {g.Name}");
            }
            if (st.Enabled)
            {
                InstallFiles(g);
                if (LaunchOptionsOutOfDate(g)) needSteam.Add(g);
            }
        }
        State.Save();
        return needSteam;
    }

    public Profile ProfileFor(GameInfo g) => Profiles.For(g);

    /// <summary>One short sentence for the game's row in the window.</summary>
    public string Describe(GameInfo g)
    {
        var st = State.For(g.AppId);
        var p = ProfileFor(g);
        if (g.ExePath == null) return "Couldn't find this game's program file.";
        if (!st.Enabled) return "Not changed.";
        if (st.Unsupported) return "This game isn't supported yet. Use \"Save a report\".";
        var text = $"Fix level {st.Level} of {p.MaxLevel}: {p.Level(st.Level).Label}.";
        if (!WrapperAllowed(g, out var why)) text += $" ({why})";
        return text;
    }

    public bool WrapperAllowed(GameInfo g, out string why)
    {
        why = "";
        if (!g.IsX64) { why = "launch options only: not a 64-bit Intel/AMD game"; return false; }
        if (g.AntiCheat != null) { why = "launch options only: this game uses anti-cheat"; return false; }
        if (g.ForeignProxy != null) { why = "launch options only: another mod is installed"; return false; }
        if (!Directory.Exists(AppPaths.WrapperPayloadDir)) { why = "wrapper files missing from install"; return false; }
        return true;
    }

    // ------------------------------------------------------------ switches --

    /// <summary>Turns the fix on at a level. Launch options need Steam closed,
    /// so callers wrap this in <see cref="WithSteamClosed"/> when it returns true.</summary>
    public void Enable(GameInfo g, int level, bool byUser)
    {
        var st = State.For(g.AppId);
        st.Enabled = true;
        st.Level = Math.Clamp(level, 1, ProfileFor(g).MaxLevel);
        st.Unsupported = false;
        st.CrashesAtCurrentLevel = 0;
        if (byUser) st.UserChoseSetting = true;
        State.Save();
        InstallFiles(g);
        EnsureWatcherAutostart();
    }

    public void Disable(GameInfo g, bool byUser)
    {
        var st = State.For(g.AppId);
        st.Enabled = false;
        st.Unsupported = false;
        if (byUser) st.UserChoseSetting = true;
        State.Save();
        Journal.Undo(c => c.AppId == g.AppId && c.Kind == "FileAdded");
    }

    /// <summary>One step up the ladder after a crash. Returns false when there is no higher step.</summary>
    public bool Escalate(GameInfo g, string reason)
    {
        var st = State.For(g.AppId);
        st.LastCrashUtc = DateTime.UtcNow;
        st.LastCrashReason = reason;
        var max = ProfileFor(g).MaxLevel;
        if (st.Level >= max)
        {
            st.Unsupported = true;
            State.Save();
            AppLog.Write($"{g.Name}: crashed at top level {st.Level} ({reason}); marked unsupported");
            return false;
        }
        AppLog.Write($"{g.Name}: crashed at level {st.Level} ({reason}); moving to {st.Level + 1}");
        Enable(g, st.Level + 1, byUser: false);
        return true;
    }

    // --------------------------------------------------------------- files --

    private void InstallFiles(GameInfo g)
    {
        if (g.ExePath == null) return;
        var st = State.For(g.AppId);
        var level = ProfileFor(g).Level(st.Level);
        if (!level.InstallWrapper || !WrapperAllowed(g, out _))
        {
            Journal.Undo(c => c.AppId == g.AppId && c.Kind == "FileAdded");
            return;
        }
        var gameDir = Path.GetDirectoryName(g.ExePath)!;
        try
        {
            foreach (var dll in GameInspector.ProxyDlls)
            {
                var src = Path.Combine(AppPaths.WrapperPayloadDir, dll);
                var dst = Path.Combine(gameDir, dll);
                if (!File.Exists(src)) continue;
                if (File.Exists(dst) && !GameInspector.IsOurFile(dst)) return;  // never overwrite another mod
                if (!File.Exists(dst) || !SameBytes(src, dst)) File.Copy(src, dst, overwrite: true);
                if (!Journal.HasFile(dst)) Journal.Add(new Change { Kind = "FileAdded", AppId = g.AppId, Path = dst });
            }
            var cfg = Path.Combine(gameDir, "gpuwrap.json");
            if (File.Exists(cfg) && !GameInspector.IsOurFile(cfg)) return;
            AtomicFile.WriteAllText(cfg, WrapperConfig(g, st.Level));
            if (!Journal.HasFile(cfg)) Journal.Add(new Change { Kind = "FileAdded", AppId = g.AppId, Path = cfg });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Usually the game is running and has the DLLs open. Next start retries.
            AppLog.Write($"{g.Name}: could not copy wrapper files: {ex.Message}");
        }
    }

    private string WrapperConfig(GameInfo g, int level)
    {
        var p = ProfileFor(g);
        var obj = p.Level(level).Wrapper?.DeepClone() as JsonObject ?? new JsonObject();
        obj["writtenBy"] = "Game Fixer";   // GameInspector.ConfigMarker
        obj["profile"] = Path.GetFileNameWithoutExtension(p.FileName) is { Length: > 0 } f ? f : p.Name;
        obj["level"] = level;
        obj["game"] = g.Name;
        // Indented output writes "key": value, which is what GameInspector.ConfigMarker expects.
        return obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static bool SameBytes(string a, string b)
    {
        var fa = new FileInfo(a); var fb = new FileInfo(b);
        return fa.Length == fb.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    // ------------------------------------------------------ launch options --

    private string DesiredOptions(GameInfo g)
    {
        var st = State.For(g.AppId);
        return st.Enabled ? ProfileFor(g).Level(st.Level).LaunchOptions.Trim() : "";
    }

    public bool LaunchOptionsOutOfDate(GameInfo g)
    {
        if (SteamDir == null) return false;
        var desired = DesiredOptions(g);
        foreach (var cfg in LaunchOptions.ConfigFiles(SteamDir))
        {
            var ours = Journal.Changes.LastOrDefault(c => c.Kind == "LaunchOptions" && c.AppId == g.AppId &&
                                                          string.Equals(c.ConfigFile, cfg, StringComparison.OrdinalIgnoreCase));
            if (desired.Length == 0)
            {
                if (ours != null) return true;  // our old change still needs removing
                continue;
            }
            string? current;
            try { current = LaunchOptions.Get(cfg, g.AppId); }
            catch (Exception ex) when (ex is IOException or FormatException) { continue; }
            if (ours == null)
            {
                if (LaunchOptions.Combine(desired, current) != (current ?? "")) return true;
            }
            else if (current != ours.NewValue || ours.NewValue != LaunchOptions.Combine(desired, ours.OldValue))
            {
                return true;  // a different level wants other options, or Steam/the user changed them
            }
        }
        return false;
    }

    /// <summary>Brings Steam's launch options in line with the current state for these games.
    /// Steam must already be closed (see <see cref="WithSteamClosed"/>).</summary>
    public void SyncLaunchOptions(IEnumerable<GameInfo> games)
    {
        if (SteamDir == null) return;
        foreach (var g in games)
        {
            // Remove our earlier change first so we always build on the user's original value.
            Journal.Undo(c => c.AppId == g.AppId && c.Kind == "LaunchOptions");
            var desired = DesiredOptions(g);
            if (desired.Length == 0) continue;
            foreach (var cfg in LaunchOptions.ConfigFiles(SteamDir))
            {
                try
                {
                    var current = LaunchOptions.Get(cfg, g.AppId);
                    var next = LaunchOptions.Combine(desired, current);
                    if (next == (current ?? "")) continue;
                    LaunchOptions.Set(cfg, g.AppId, next);
                    Journal.Add(new Change { Kind = "LaunchOptions", AppId = g.AppId, ConfigFile = cfg, OldValue = current, NewValue = next });
                    AppLog.Write($"{g.Name}: launch options '{current}' -> '{next}' in {cfg}");
                }
                catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or UnauthorizedAccessException)
                {
                    AppLog.Write($"{g.Name}: launch options not changed in {cfg}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Closes Steam if it is running, runs the action, and starts Steam again.
    /// Returns false if Steam would not close.</summary>
    public bool WithSteamClosed(Action action, bool restartSteam = true)
    {
        if (SteamDir == null) { action(); return true; }
        bool wasRunning = SteamLibrary.IsSteamRunning();
        if (wasRunning && !SteamLibrary.ShutdownSteam(SteamDir, TimeSpan.FromSeconds(45)))
        {
            AppLog.Write("Steam did not close; launch options not changed");
            return false;
        }
        try { action(); }
        finally { if (wasRunning && restartSteam) SteamLibrary.StartSteam(SteamDir); }
        return true;
    }

    // ---------------------------------------------------------------- undo --

    public int UndoEverything(bool restartSteam)
    {
        int failures = 0;
        WithSteamClosed(() => failures = Journal.Undo(_ => true), restartSteam);
        foreach (var st in State.Games.Values) { st.Enabled = false; st.Unsupported = false; }
        State.AutoEnableKnownGames = false;
        State.Save();
        StopWatcher();
        AppLog.Write($"undo everything: {failures} change(s) could not be reversed");
        return failures;
    }

    // ------------------------------------------------------------- watcher --

    public void EnsureWatcherAutostart()
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        var want = $"\"{exe}\" --watch";
        if (run.GetValue(RunValueName) as string == want) return;
        run.SetValue(RunValueName, want);
        if (!Journal.Changes.Any(c => c.Kind == "RunKey"))
            Journal.Add(new Change { Kind = "RunKey", ValueName = RunValueName });
        try { Process.Start(new ProcessStartInfo(exe, "--watch") { UseShellExecute = false }); }
        catch (Exception ex) { AppLog.Write($"could not start watcher: {ex.Message}"); }
    }

    private static void StopWatcher()
    {
        var me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("GameFixer"))
        {
            if (p.Id == me) continue;
            try
            {
                // The watcher is the only other GameFixer process that stays running.
                if (p.MainWindowHandle == IntPtr.Zero) p.Kill();
            }
            catch (Exception ex) { AppLog.Write($"stop watcher: {ex.Message}"); }
        }
    }
}

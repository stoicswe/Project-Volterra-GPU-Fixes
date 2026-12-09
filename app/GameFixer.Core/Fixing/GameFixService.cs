using System.Text.Json;
using System.Text.Json.Nodes;
using GameFixer.Platform;
using GameFixer.Steam;

namespace GameFixer.Fixing;

/// <summary>What the watcher should tell the player after a crash.</summary>
public sealed record CrashResponse(string Title, string Message, bool NeedsSteamRestart, Outcome Outcome);

/// <summary>
/// Everything behind the "Fix this game" switch: wrapper files, gpuwrap.json,
/// Steam launch options, escalation, and undo.
///
/// Rules every method follows:
/// * Never throws for things that can go wrong on a real PC (locked files,
///   damaged Steam files, Steam refusing to close). It returns an
///   <see cref="Outcome"/> with a plain sentence for the player, and logs details.
/// * Every change is journaled before moving on, so undo works after a crash.
/// * A failure for one game or one Steam account never stops the others.
///
/// Not thread-safe; the window and the watcher each use their own instance and
/// call <see cref="Reload"/> before acting.
/// </summary>
public sealed class GameFixService
{
    public const string WatcherAutostartName = "GameFixerWatcher";

    private readonly AppLayout _layout;
    private readonly ISystem _system;

    public AppState State { get; private set; }
    public ChangeJournal Journal { get; private set; }
    public ProfileStore Profiles { get; }
    public List<GameInfo> Games { get; private set; } = new();
    public string? SteamDir { get; }

    public GameFixService(AppLayout layout, ISystem system)
    {
        _layout = layout;
        _system = system;
        State = AppState.Load(layout.StateFile);
        Journal = new ChangeJournal(layout.UserJournalFile, system);
        Profiles = new ProfileStore(layout.ProfilesDir);
        try { SteamDir = system.FindSteamDir(); }
        catch (Exception ex) { AppLog.Warn("steam", "could not look up Steam", ex); }
    }

    /// <summary>Re-reads state and journal (the other process may have changed them).</summary>
    public void Reload()
    {
        State = AppState.Load(_layout.StateFile);
        Journal = new ChangeJournal(_layout.UserJournalFile, _system);
    }

    internal void SaveState()
    {
        try { State.Save(_layout.StateFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The fix itself is already applied; only the memory of it is at risk.
            AppLog.Error("state", "could not save state.json", ex);
        }
    }

    // ------------------------------------------------------------- discovery --

    /// <summary>Finds games, switches known ones on the first time they are seen,
    /// and re-copies wrapper files a game update may have removed.
    /// NeedSteam lists games whose launch options still need Steam closed.</summary>
    public (Outcome Outcome, List<GameInfo> NeedSteam) Refresh()
    {
        var outcome = new Outcome();
        Games = new();
        var needSteam = new List<GameInfo>();
        if (SteamDir == null)
        {
            outcome.Add(Problem.SteamNotFound, "", "no Steam install found");
            return (outcome, needSteam);
        }
        foreach (var (id, name, dir) in SteamLibrary.InstalledGames(SteamDir))
        {
            var g = new GameInfo { AppId = id, Name = name, InstallDir = dir };
            GameInspector.Inspect(g, _system);
            Games.Add(g);
        }
        AppLog.Info("refresh", $"found {Games.Count} game(s) in {SteamDir}");

        foreach (var g in Games)
        {
            bool known = State.Games.ContainsKey(g.AppId);
            var st = State.For(g.AppId);
            if (!known && State.AutoEnableKnownGames && Profiles.HasOwnProfile(g.AppId))
            {
                st.Enabled = true;
                st.Level = 1;
                AppLog.Info("refresh", $"switched on known game {g.Name}");
            }
            if (!st.Enabled) continue;
            outcome.Merge(InstallFiles(g));
            if (LaunchOptionsOutOfDate(g)) needSteam.Add(g);
        }
        SaveState();
        // Games switched on automatically need the crash watcher too.
        if (Games.Any(g => State.For(g.AppId).Enabled)) EnsureWatcherAutostart();
        return (outcome, needSteam);
    }

    public GameInfo? Find(int appId) => Games.FirstOrDefault(g => g.AppId == appId);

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
        if (st.SystemCrashLevel is int bad) text += $" (Level {bad} restarted the PC before.)";
        if (WrapperProblem(g) is Problem why) text += " " + why switch
        {
            Problem.AntiCheat => "(Launch options only: this game uses anti-cheat.)",
            Problem.AnotherMod => "(Launch options only: another mod is installed.)",
            Problem.NotX64 => "(Launch options only.)",
            Problem.WrapperTurnedOff => "(Crash protection is off for this game because it stopped the game from starting.)",
            _ => "",
        };
        return text;
    }

    /// <summary>Why the wrapper can't be used for this game, or null if it can.</summary>
    public Problem? WrapperProblem(GameInfo g)
    {
        if (State.For(g.AppId).WrapperDisabled) return Problem.WrapperTurnedOff;
        if (!g.IsX64) return Problem.NotX64;
        if (g.AntiCheat != null) return Problem.AntiCheat;
        if (g.ForeignProxy != null) return Problem.AnotherMod;
        return null;
    }

    // ------------------------------------------------------------ switches --

    /// <summary>Turns the fix on at a level (files only). If <see cref="LaunchOptionsOutOfDate"/>
    /// is true afterwards, call <see cref="ApplyLaunchOptions"/> to finish.</summary>
    public Outcome Enable(GameInfo g, int level, bool byUser)
    {
        var st = State.For(g.AppId);
        st.Enabled = true;
        st.Level = Math.Clamp(level, 1, ProfileFor(g).MaxLevel);
        st.Unsupported = false;
        st.CrashesAtCurrentLevel = 0;
        if (byUser) st.UserChoseSetting = true;
        SaveState();
        AppLog.Info("fix", $"{g.Name}: on at level {st.Level} ({(byUser ? "player" : "automatic")})");
        var outcome = InstallFiles(g);
        EnsureWatcherAutostart();
        return outcome;
    }

    public Outcome Disable(GameInfo g, bool byUser)
    {
        var st = State.For(g.AppId);
        st.Enabled = false;
        st.Unsupported = false;
        if (byUser) st.UserChoseSetting = true;
        SaveState();
        AppLog.Info("fix", $"{g.Name}: off ({(byUser ? "player" : "automatic")})");
        return RemoveFiles(g).Merge(SyncEmulation(g));
    }

    /// <summary>One step up the ladder. At the top, marks the game unsupported instead.</summary>
    /// <param name="byUser">The player pressed "Try a stronger fix": allowed to go
    /// past the level where the whole PC went down before.</param>
    public Outcome Escalate(GameInfo g, string reason, bool byUser = false)
    {
        var st = State.For(g.AppId);
        st.LastCrashUtc = DateTime.UtcNow;
        st.LastCrashReason = reason;
        var profile = ProfileFor(g);
        var max = profile.MaxLevel;
        // A level that took the whole PC down is never picked automatically again,
        // nor any level above it, except one that draws on the CPU (can't crash the PC).
        if (!byUser && st.SystemCrashLevel is int bad && st.Level + 1 >= bad)
        {
            if (profile.SoftwareLevelAbove(st.Level) is int soft)
            {
                AppLog.Info("fix", $"{g.Name}: {reason}; level {st.Level} -> {soft} (software; level {bad} restarted the PC)");
                return Enable(g, soft, byUser: false);
            }
            max = Math.Min(max, bad - 1);
        }
        if (st.Level >= max)
        {
            st.Unsupported = true;
            SaveState();
            return new Outcome().Add(Problem.NoStrongerFix, g.Name, $"crashed at top level {st.Level} of {max}: {reason}");
        }
        AppLog.Info("fix", $"{g.Name}: {reason}; level {st.Level} -> {st.Level + 1}");
        return Enable(g, st.Level + 1, byUser: false);
    }

    /// <summary>"Try a gentler fix": one level down. For when a stronger level made
    /// things worse (e.g. the PC restarts), which the watcher can't always tell.</summary>
    public Outcome StepDown(GameInfo g)
    {
        var st = State.For(g.AppId);
        if (st.Level <= 1) return new Outcome();
        AppLog.Info("fix", $"{g.Name}: player asked for a gentler fix; level {st.Level} -> {st.Level - 1}");
        return Enable(g, st.Level - 1, byUser: true);
    }

    /// <summary>Called by the watcher after every finished run of a fixed game.</summary>
    public CrashResponse? HandleRun(GameInfo g, CrashVerdict verdict)
    {
        AppLog.Info("crash", $"{g.Name}: {verdict.Reason} ({verdict.Detail})");
        if (!verdict.Crashed) return null;
        var st = State.For(g.AppId);

        if (verdict.WrapperSuspect && !st.WrapperDisabled)
        {
            var o = TurnOffWrapper(g, verdict.Reason);
            return new CrashResponse($"{g.Name} couldn't start with crash protection",
                                     UserText.For(Problem.WrapperTurnedOff, g.Name), false, o);
        }

        if (verdict.SystemCrash) return HandleSystemCrash(g, verdict);

        if (!State.AutoEscalate)
        {
            st.LastCrashUtc = DateTime.UtcNow;
            st.LastCrashReason = verdict.Reason;
            st.CrashesAtCurrentLevel++;
            SaveState();
            return new CrashResponse($"{g.Name} crashed", "Open Game Fixer and press \"Try a stronger fix\".", false, new Outcome());
        }

        var outcome = Escalate(g, verdict.Reason);
        if (outcome.Has(Problem.NoStrongerFix))
            return new CrashResponse($"{g.Name} still crashes", UserText.For(Problem.NoStrongerFix, g.Name), false, outcome);

        bool steam = LaunchOptionsOutOfDate(g);
        var msg = steam ? "Steam will close and reopen by itself. Then play again." : "Just start the game again from Steam.";
        if (!outcome.Ok) msg += "\n\n" + outcome.UserSummary;
        return new CrashResponse($"Applied a stronger fix to {g.Name}", msg, steam, outcome);
    }

    /// <summary>
    /// The whole PC went down while the game ran (graphics driver bugcheck or hard
    /// freeze). A stronger level adds work-arounds, and some (D3D11On12) move the
    /// game onto a different, less tested driver path, so climbing further is the
    /// wrong answer here. Step one level down instead, and remember the level so
    /// automatic escalation never picks it again. Done even with AutoEscalate off:
    /// a level that crashes Windows must not stay on.
    /// </summary>
    private CrashResponse HandleSystemCrash(GameInfo g, CrashVerdict verdict)
    {
        var st = State.For(g.AppId);
        var at = st.Level;
        st.LastCrashUtc = DateTime.UtcNow;
        st.LastCrashReason = verdict.Reason;
        st.SystemCrashes++;
        st.SystemCrashLevel = st.SystemCrashLevel is int prev ? Math.Min(prev, at) : at;
        AppLog.Warn("crash", $"{g.Name}: {verdict.Reason} at level {at}; system crashes so far: {st.SystemCrashes}");

        var title = $"Your PC restarted while {g.Name} was running";
        const string tips = "Lower the game's graphics settings and frame rate limit before playing again.";
        if (ProfileFor(g).Level(at).IsSoftware)
        {
            // Drawing on the CPU doesn't use the graphics driver, so this wasn't the GPU.
            SaveState();
            return new CrashResponse(title,
                $"{g.Name} wasn't using the graphics chip, so this restart probably had another cause (overheating, power, or another driver). If it happens again, press \"Save a report\" and send the file.",
                false, new Outcome());
        }
        // Already stepped all the way down: the GPU path itself is the problem.
        if (at <= 1 && ProfileFor(g).SoftwareLevelAbove(at) is int soft)
        {
            AppLog.Info("fix", $"{g.Name}: whole-PC crash at level 1; level 1 -> {soft} (software)");
            var o = Enable(g, soft, byUser: false);
            bool restart = LaunchOptionsOutOfDate(g);
            var m = $"The graphics driver crashed and took Windows down with it, even on the gentlest fix. Game Fixer switched {g.Name} to drawing on the processor instead of the graphics chip. It will be slow, but it can't crash the PC.";
            if (restart) m += " Steam will close and reopen by itself.";
            if (!o.Ok) m += "\n\n" + o.UserSummary;
            return new CrashResponse(title, m, restart, o);
        }
        if (at <= 1)
        {
            SaveState();
            return new CrashResponse(title,
                $"The graphics driver crashed and took Windows down with it. {g.Name} is already on the gentlest fix, so Game Fixer can't do more for it yet. {tips} If it happens again, press \"Save a report\" and send the file.",
                false, new Outcome());
        }
        AppLog.Info("fix", $"{g.Name}: whole-PC crash at level {at}; level {at} -> {at - 1}");
        var outcome = Enable(g, at - 1, byUser: false);
        bool steam = LaunchOptionsOutOfDate(g);
        var msg = $"The graphics driver crashed and took Windows down with it. Game Fixer moved {g.Name} back to fix level {at - 1} and won't use level {at} again by itself. {tips}";
        if (steam) msg += " Steam will close and reopen by itself.";
        if (!outcome.Ok) msg += "\n\n" + outcome.UserSummary;
        return new CrashResponse(title, msg, steam, outcome);
    }

    /// <summary>Removes the proxy DLLs from one game for good (until the player
    /// turns the fix off and on again). Launch options stay.</summary>
    public Outcome TurnOffWrapper(GameInfo g, string reason)
    {
        var st = State.For(g.AppId);
        st.WrapperDisabled = true;
        st.WrapperDisabledReason = reason;
        SaveState();
        AppLog.Warn("fix", $"{g.Name}: wrapper turned off: {reason}");
        var outcome = RemoveFiles(g);
        return outcome.Add(Problem.WrapperTurnedOff, g.Name, reason);
    }

    // --------------------------------------------------------------- files --

    private Outcome RemoveFiles(GameInfo g)
    {
        var outcome = new Outcome();
        foreach (var (change, error) in Journal.Undo(c => c.AppId == g.AppId && c.Kind == "FileAdded"))
            outcome.Add(UserText.ForFileError(error), g.Name, $"could not remove {change.Path}", error);
        return outcome;
    }

    /// <summary>Puts the wrapper DLLs and gpuwrap.json next to the game exe, or removes
    /// them when this level/game shouldn't have them. New files are copied under a
    /// temporary name first and swapped in at the end, so a failure while copying
    /// never leaves a half-written DLL in the game folder.</summary>
    internal Outcome InstallFiles(GameInfo g)
    {
        var outcome = new Outcome();
        if (g.ExePath == null) return outcome.Add(Problem.ExeNotFound, g.Name, $"no exe in {g.InstallDir}");

        // Emulation settings don't depend on the wrapper: 32-bit games, anti-cheat
        // games and games with another mod get them too.
        outcome.Merge(SyncEmulation(g));

        var st = State.For(g.AppId);
        var level = ProfileFor(g).Level(st.Level);
        var problem = WrapperProblem(g);
        if (!level.InstallWrapper || problem != null)
        {
            outcome.Merge(RemoveFiles(g));
            if (problem is Problem p && p != Problem.WrapperTurnedOff)
                outcome.Add(p, g.Name, p switch
                {
                    Problem.AnotherMod => $"foreign {g.ForeignProxy}",
                    Problem.AntiCheat => $"anti-cheat marker {g.AntiCheat}",
                    _ => $"exe machine 0x{g.ExeMachine:X4}",
                });
            return outcome;
        }

        var gameDir = Path.GetDirectoryName(g.ExePath)!;
        var plan = new List<(string Dst, Action<string> WriteTo)>();
        foreach (var dll in GameInspector.ProxyDlls)
        {
            var src = Path.Combine(_layout.WrapperPayloadDir, dll);
            if (!File.Exists(src))
                return outcome.Add(Problem.WrapperPayloadMissing, g.Name, $"{src} missing; nothing installed for {g.Name}");
            var dst = Path.Combine(gameDir, dll);
            if (!File.Exists(dst) || !SameBytes(src, dst)) plan.Add((dst, tmp => File.Copy(src, tmp, overwrite: true)));
        }
        var cfg = Path.Combine(gameDir, GameInspector.ConfigFileName);
        if (File.Exists(cfg) && !GameInspector.IsOurFile(cfg, _system))
            return outcome.Add(Problem.AnotherMod, g.Name, $"{cfg} exists and isn't ours");
        var cfgText = WrapperConfig(g, st.Level);
        if (!File.Exists(cfg) || SafeRead(cfg) != cfgText) plan.Add((cfg, tmp => File.WriteAllText(tmp, cfgText)));

        // Stage every file next to its target.
        var staged = new List<(string Tmp, string Dst)>();
        try
        {
            foreach (var (dst, write) in plan)
            {
                var tmp = dst + ".gamefixer-new";
                write(tmp);
                staged.Add((tmp, dst));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (tmp, _) in staged) TryDelete(tmp);
            TryDelete(plan[staged.Count].Dst + ".gamefixer-new");
            return outcome.Add(UserText.ForFileError(ex), g.Name, $"could not stage wrapper files in {gameDir}; nothing changed", ex);
        }

        // Swap them in. Each DLL is independent, so if the game has one file
        // open the others still go in, and the next start retries the rest.
        foreach (var (tmp, dst) in staged)
        {
            try
            {
                if (File.Exists(dst) && !GameInspector.IsOurFile(dst, _system))
                {
                    TryDelete(tmp);
                    outcome.Add(Problem.AnotherMod, g.Name, $"{dst} appeared and isn't ours; left alone");
                    continue;
                }
                File.Move(tmp, dst, overwrite: true);
                AppLog.Info("files", $"{g.Name}: installed {dst}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(tmp);
                outcome.Add(UserText.ForFileError(ex), g.Name, $"could not replace {dst}", ex);
            }
        }

        // Journal every file of ours that is in place, including ones from an earlier run.
        foreach (var dst in GameInspector.ProxyDlls.Select(d => Path.Combine(gameDir, d)).Append(cfg))
            if (File.Exists(dst) && !Journal.HasFile(dst) && GameInspector.IsOurFile(dst, _system))
                Journal.Add(new Change { Kind = "FileAdded", AppId = g.AppId, Path = dst });
        return outcome;
    }

    internal string WrapperConfig(GameInfo g, int level)
    {
        var p = ProfileFor(g);
        var obj = p.Level(level).Wrapper?.DeepClone() as JsonObject ?? new JsonObject();
        obj["writtenBy"] = "Game Fixer";   // GameInspector.ConfigMarker
        obj["profile"] = Path.GetFileNameWithoutExtension(p.FileName) is { Length: > 0 } f ? f : p.Name;
        obj["level"] = level;
        obj["game"] = g.Name;
        // Indented output writes "key": value, which ConfigMarker and the wrapper's reader expect.
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool SameBytes(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            return fa.Length == fb.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("files", $"could not delete temporary {path}", ex);
        }
    }

    // --------------------------------------------------- emulation settings --

    /// <summary>The Windows on Arm emulation flags the game's current level wants.
    /// None for native Arm64 games (Windows ignores them there) and for games that are off.</summary>
    internal string[] DesiredEmulation(GameInfo g)
    {
        var st = State.For(g.AppId);
        if (!st.Enabled || g.ExePath == null || g.ExeMachine == GameInspector.MachineArm64) return Array.Empty<string>();
        return EmulationSettings.FlagsFor(ProfileFor(g).Level(st.Level).Emulation);
    }

    private Change? EmulationChange(GameInfo g) =>
        Journal.Changes.LastOrDefault(c => c.Kind == "Emulation" && c.AppId == g.AppId &&
                                           string.Equals(c.Path, g.ExePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Brings the exe's emulation settings in line with the current level.
    /// Our flags are added to whatever else the value holds and are journaled with
    /// the value as it was, so undo puts back exactly what the player had. If the
    /// player chose emulation settings themselves, they win and nothing is changed.</summary>
    internal Outcome SyncEmulation(GameInfo g)
    {
        var outcome = new Outcome();
        if (g.ExePath == null) return outcome;
        var desired = DesiredEmulation(g);
        var ours = EmulationChange(g);
        try
        {
            if (desired.Length == 0)
            {
                if (ours != null)
                    foreach (var (change, error) in Journal.Undo(c => c == ours))
                        outcome.Add(Problem.EmulationNotChanged, g.Name, $"could not reverse {change}", error);
                return outcome;
            }

            var current = _system.GetCompatLayers(g.ExePath);
            var ourFlags = ours == null ? Array.Empty<string>()
                : EmulationSettings.Tokens(ours.NewValue, out _)
                    .Where(t => EmulationSettings.AllArm64Flags.Contains(t))
                    .Except(EmulationSettings.Tokens(ours.OldValue, out _), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            if (EmulationSettings.HasForeignArm64Flags(current, ourFlags))
            {
                AppLog.Info("emulation", $"{g.Name}: the player chose emulation settings ('{current}'); leaving them");
                return outcome;
            }
            var next = EmulationSettings.Merge(current, ourFlags, desired);
            if (next == current) return outcome;
            _system.SetCompatLayers(g.ExePath, next);
            AppLog.Info("emulation", $"{g.Name}: emulation settings '{current}' -> '{next}' for {g.ExePath}");
            if (ours == null)
                Journal.Add(new Change { Kind = "Emulation", AppId = g.AppId, Path = g.ExePath, OldValue = current, NewValue = next });
            else
            {
                ours.NewValue = next;  // OldValue stays what the player had before our first change
                Journal.Save();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            outcome.Add(Problem.EmulationNotChanged, g.Name, $"emulation settings not changed for {g.ExePath}", ex);
        }
        return outcome;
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
            var ours = LastLaunchChange(g.AppId, cfg);
            if (desired.Length == 0)
            {
                if (ours != null) return true;  // our old change still needs removing
                continue;
            }
            string? current;
            try { current = LaunchOptions.Get(cfg, g.AppId); }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { continue; }
            if (ours == null)
            {
                if (LaunchOptions.Combine(desired, current) != (current ?? "")) return true;
            }
            else if (current != ours.NewValue || ours.NewValue != LaunchOptions.Combine(desired, ours.OldValue))
            {
                return true;  // a different level wants other options, or Steam/the player changed them
            }
        }
        return false;
    }

    private Change? LastLaunchChange(int appId, string cfg) =>
        Journal.Changes.LastOrDefault(c => c.Kind == "LaunchOptions" && c.AppId == appId &&
                                           string.Equals(c.ConfigFile, cfg, StringComparison.OrdinalIgnoreCase));

    /// <summary>Brings Steam's launch options in line with the current state.
    /// Steam must already be closed; use <see cref="ApplyLaunchOptions"/>.
    /// A damaged settings file for one Steam account doesn't stop the others.</summary>
    public Outcome SyncLaunchOptions(IEnumerable<GameInfo> games)
    {
        var outcome = new Outcome();
        if (SteamDir == null) return outcome.Add(Problem.SteamNotFound, "", "no Steam install");
        foreach (var g in games)
        {
            // Remove our earlier change first so we always build on the player's own value.
            foreach (var (change, error) in Journal.Undo(c => c.AppId == g.AppId && c.Kind == "LaunchOptions"))
                outcome.Add(LaunchProblem(error), g.Name, $"could not remove earlier {change}", error);

            var desired = DesiredOptions(g);
            if (desired.Length == 0) continue;
            foreach (var cfg in LaunchOptions.ConfigFiles(SteamDir))
            {
                if (LastLaunchChange(g.AppId, cfg) != null) continue;  // its undo failed above; don't stack on it
                try
                {
                    var current = LaunchOptions.Get(cfg, g.AppId);
                    var next = LaunchOptions.Combine(desired, current);
                    if (next == (current ?? "")) continue;
                    LaunchOptions.Set(cfg, g.AppId, next);
                    Journal.Add(new Change { Kind = "LaunchOptions", AppId = g.AppId, ConfigFile = cfg, OldValue = current, NewValue = next });
                    AppLog.Info("steam", $"{g.Name}: launch options '{current}' -> '{next}' in {cfg}");
                }
                catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or UnauthorizedAccessException)
                {
                    outcome.Add(LaunchProblem(ex), g.Name, $"launch options not changed in {cfg}", ex);
                }
            }
        }
        return outcome;
    }

    private static Problem LaunchProblem(Exception ex) => ex switch
    {
        InvalidDataException => Problem.SteamConfigUnrecognized,
        UnauthorizedAccessException => Problem.NoPermission,
        _ => Problem.SteamConfigUnreadable,
    };

    public Outcome ApplyLaunchOptions(IEnumerable<GameInfo> games, bool restartSteam = true) =>
        WithSteamClosed(() => SyncLaunchOptions(games.ToList()), restartSteam);

    /// <summary>Closes Steam if it is running, runs the action, and starts Steam
    /// again (also when the action fails).</summary>
    public Outcome WithSteamClosed(Func<Outcome> action, bool restartSteam = true)
    {
        if (SteamDir == null) return action();
        bool wasRunning = _system.IsSteamRunning();
        if (wasRunning)
        {
            AppLog.Info("steam", "closing Steam");
            if (!_system.ShutdownSteam(SteamDir, TimeSpan.FromSeconds(45)))
                return new Outcome().Add(Problem.SteamWouldNotClose, "", "Steam still running after 45 s; nothing changed");
        }
        try { return action(); }
        catch (Exception ex)
        {
            AppLog.Error("steam", "unexpected error while Steam was closed", ex);
            return new Outcome().Add(Problem.SteamConfigUnreadable, "", "unexpected error", ex);
        }
        finally
        {
            if (wasRunning && restartSteam)
            {
                try { _system.StartSteam(SteamDir); AppLog.Info("steam", "started Steam again"); }
                catch (Exception ex) { AppLog.Warn("steam", "could not start Steam again", ex); }
            }
        }
    }

    // ---------------------------------------------------------------- undo --

    /// <summary>Reverses every per-user change. Files and autostart are undone even
    /// when Steam won't close; launch options then stay for a later retry.</summary>
    public Outcome UndoEverything(bool restartSteam)
    {
        var outcome = new Outcome();
        if (Journal.WasDamaged)
            outcome.Add(Problem.UndoIncomplete, "", "change journal was damaged; some changes may not be known");

        var closed = WithSteamClosed(() =>
        {
            var o = new Outcome();
            foreach (var (c, e) in Journal.Undo(c => c.Kind == "LaunchOptions"))
                o.Add(Problem.UndoIncomplete, "", $"could not reverse {c}", e);
            return o;
        }, restartSteam);
        outcome.Merge(closed);

        foreach (var (c, e) in Journal.Undo(c => c.Kind != "LaunchOptions"))
            outcome.Add(Problem.UndoIncomplete, "", $"could not reverse {c}", e);
        if (closed.Has(Problem.SteamWouldNotClose))
            outcome.Add(Problem.UndoIncomplete, "", "launch options left in place because Steam didn't close");

        foreach (var st in State.Games.Values) { st.Enabled = false; st.Unsupported = false; }
        State.AutoEnableKnownGames = false;
        SaveState();
        try { _system.StopWatcher(); }
        catch (Exception ex) { AppLog.Warn("undo", "could not stop the watcher", ex); }
        AppLog.Info("undo", $"undo everything finished: {(outcome.Ok ? "complete" : "incomplete")}");
        return outcome;
    }

    // ------------------------------------------------------------- watcher --

    public void EnsureWatcherAutostart()
    {
        try
        {
            var exe = _system.CurrentExe;
            if (exe == null) return;
            var want = $"\"{exe}\" --watch";
            if (_system.GetAutostart(WatcherAutostartName) == want) return;
            _system.SetAutostart(WatcherAutostartName, want);
            if (!Journal.Changes.Any(c => c.Kind == "RunKey"))
                Journal.Add(new Change { Kind = "RunKey", ValueName = WatcherAutostartName });
            _system.StartWatcher();
        }
        catch (Exception ex)
        {
            // Fixes still work; only automatic escalation is lost until next time.
            AppLog.Warn("watcher", "could not set up the crash watcher", ex);
        }
    }
}

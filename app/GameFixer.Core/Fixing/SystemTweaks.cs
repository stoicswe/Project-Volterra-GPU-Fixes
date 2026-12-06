using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>
/// Machine-wide GPU timeout (TDR) settings from the design doc, section 6.
/// HKLM\System\CurrentControlSet\Control\GraphicsDrivers, REG_DWORD, reboot needed.
/// Microsoft documents these keys for testing and debugging; the values are a
/// starting point [not yet tested on the Dev Kit].
/// </summary>
public sealed class SystemTweaks
{
    public const string KeyPath = @"System\CurrentControlSet\Control\GraphicsDrivers";

    public static readonly (string Name, int Value)[] Values =
    {
        ("TdrDelay", 8),     // default 2 s: how long the GPU may run one job before Windows resets it
        ("TdrDdiDelay", 15), // default 5 s: how long a thread may stay in the driver
    };

    private readonly AppLayout _layout;
    private readonly ISystem _system;
    private readonly IMachineRegistry _registry;

    public SystemTweaks(AppLayout layout, ISystem system, IMachineRegistry registry)
    {
        _layout = layout;
        _system = system;
        _registry = registry;
    }

    public bool IsApplied()
    {
        try { return Values.All(v => _registry.GetDword(KeyPath, v.Name) == v.Value); }
        catch (Exception ex)
        {
            AppLog.Warn("tdr", "could not read the GPU timeout settings", ex);
            return false;
        }
    }

    /// <summary>[admin] Restore point, then the values. Safe to run again: the
    /// original values are recorded only the first time.</summary>
    public Outcome Apply()
    {
        var outcome = new Outcome();
        if (!_system.IsAdmin) return outcome.Add(Problem.NotAdmin, "", "--apply-system needs admin");

        try
        {
            if (!_system.CreateRestorePoint("Game Fixer: before GPU timeout settings"))
                AppLog.Warn("tdr", "no restore point (System Restore off, or one was made in the last 24 h); continuing");
        }
        catch (Exception ex) { AppLog.Warn("tdr", "restore point failed; continuing", ex); }

        var journal = new ChangeJournal(_layout.SystemJournalFile, _system, _registry);
        foreach (var (name, value) in Values)
        {
            try
            {
                var old = _registry.GetDword(KeyPath, name);
                if (old == value) continue;
                if (!journal.Changes.Any(c => c.Kind == "RegistryValue" && c.ValueName == name))
                    journal.Add(new Change { Kind = "RegistryValue", RegistryKey = KeyPath, ValueName = name, OldDword = old });
                _registry.SetDword(KeyPath, name, value);
                AppLog.Info("tdr", $"set HKLM\\{KeyPath}\\{name} = {value} (was {old?.ToString() ?? "not set"})");
            }
            catch (Exception ex)
            {
                outcome.Add(Problem.RegistryError, "", $"could not set {name}", ex);
            }
        }
        return outcome;
    }

    /// <summary>[admin] Puts the recorded original values back.</summary>
    public Outcome Undo()
    {
        var outcome = new Outcome();
        if (!_system.IsAdmin) return outcome.Add(Problem.NotAdmin, "", "--undo-system needs admin");
        var journal = new ChangeJournal(_layout.SystemJournalFile, _system, _registry);
        if (journal.WasDamaged)
            outcome.Add(Problem.UndoIncomplete, "", "system journal damaged; GPU timeout values not restored");
        foreach (var (c, e) in journal.Undo(c => c.Kind == "RegistryValue"))
            outcome.Add(Problem.UndoIncomplete, "", $"could not restore {c}", e);
        return outcome;
    }
}

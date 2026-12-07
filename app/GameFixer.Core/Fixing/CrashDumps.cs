using System.Text.Json;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>
/// Windows Error Reporting "LocalDumps" for one game exe: when the game
/// crashes, Windows writes a small crash dump to %LOCALAPPDATA%\CrashDumps,
/// which "Save the logs" then picks up. Needs admin (HKLM). Only keys Game
/// Fixer created are recorded (dump-keys.json in the machine-wide data folder)
/// and only those are deleted again by <see cref="Undo"/>, so settings the
/// player or another tool made stay as they are.
/// </summary>
public sealed class CrashDumps
{
    public const string Root = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps";
    public const int DumpTypeMini = 1;
    public const int DumpCount = 5;

    private readonly AppLayout _layout;
    private readonly ISystem _system;
    private readonly IMachineRegistry _registry;

    public CrashDumps(AppLayout layout, ISystem system, IMachineRegistry registry)
    {
        _layout = layout;
        _system = system;
        _registry = registry;
    }

    public static string KeyFor(string exeName) => $@"{Root}\{Path.GetFileName(exeName)}";

    private string ListFile => Path.Combine(_layout.SystemDataDir, "dump-keys.json");

    /// <summary>Game Fixer created LocalDumps keys that "Undo everything" must remove.</summary>
    public bool AnyOurs => Load().Count > 0;

    /// <summary>True when Windows will already keep dumps for this exe.</summary>
    public bool IsOn(string exeName)
    {
        try { return _registry.KeyExists(KeyFor(exeName)); }
        catch (Exception ex)
        {
            AppLog.Warn("dumps", $"could not read {KeyFor(exeName)}", ex);
            return false;
        }
    }

    /// <summary>[admin] Turns crash dumps on for each exe that has no LocalDumps key yet.</summary>
    public Outcome Enable(IEnumerable<string> exeNames)
    {
        var outcome = new Outcome();
        if (!_system.IsAdmin) return outcome.Add(Problem.NotAdmin, "", "--enable-dumps needs admin");
        var ours = Load();
        foreach (var exe in exeNames.Select(Path.GetFileName).Where(e => !string.IsNullOrEmpty(e)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var key = KeyFor(exe!);
            try
            {
                if (_registry.KeyExists(key))
                {
                    AppLog.Info("dumps", $"HKLM\\{key} already exists; left as it is");
                    continue;
                }
                // Record first, so a crash between the two steps still gets undone.
                if (!ours.Contains(key, StringComparer.OrdinalIgnoreCase)) ours.Add(key);
                Save(ours);
                _registry.SetDword(key, "DumpType", DumpTypeMini);
                _registry.SetDword(key, "DumpCount", DumpCount);
                AppLog.Info("dumps", $"crash dumps on for {exe} (HKLM\\{key})");
            }
            catch (Exception ex)
            {
                outcome.Add(Problem.RegistryError, "", $"could not turn crash dumps on for {exe}", ex);
            }
        }
        return outcome;
    }

    /// <summary>[admin] Deletes the LocalDumps keys Game Fixer created.</summary>
    public Outcome Undo()
    {
        var outcome = new Outcome();
        var ours = Load();
        if (ours.Count == 0) return outcome;
        if (!_system.IsAdmin) return outcome.Add(Problem.NotAdmin, "", "undoing crash dump settings needs admin");
        foreach (var key in ours.ToList())
        {
            try
            {
                _registry.DeleteKey(key);
                ours.Remove(key);
                AppLog.Info("dumps", $"removed HKLM\\{key}");
            }
            catch (Exception ex)
            {
                outcome.Add(Problem.UndoIncomplete, "", $"could not remove HKLM\\{key}", ex);
            }
        }
        Save(ours);
        return outcome;
    }

    private List<string> Load()
    {
        try
        {
            return File.Exists(ListFile)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListFile)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warn("dumps", $"could not read {ListFile}", ex);
            return new();
        }
    }

    private void Save(List<string> keys)
    {
        Directory.CreateDirectory(_layout.SystemDataDir);
        File.WriteAllText(ListFile, JsonSerializer.Serialize(keys));
    }
}

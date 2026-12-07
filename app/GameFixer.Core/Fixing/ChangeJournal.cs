using System.Text.Json;
using GameFixer.Platform;
using GameFixer.Steam;

namespace GameFixer.Fixing;

/// <summary>One change Game Fixer made, with what is needed to reverse it.</summary>
public sealed class Change
{
    public string Kind { get; set; } = "";          // FileAdded | LaunchOptions | RegistryValue | RunKey | Emulation
    public int AppId { get; set; }                  // 0 for changes not tied to a game
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;

    // FileAdded
    public string? Path { get; set; }

    // LaunchOptions (ConfigFile) and Emulation (Path = game exe): values before/after
    public string? ConfigFile { get; set; }
    public string? OldValue { get; set; }           // null = there was no value
    public string? NewValue { get; set; }

    // RegistryValue (HKLM, 64-bit view) and RunKey
    public string? RegistryKey { get; set; }
    public string? ValueName { get; set; }
    public int? OldDword { get; set; }              // null = value did not exist

    public override string ToString() => Kind switch
    {
        "FileAdded" => $"file {Path}",
        "LaunchOptions" => $"launch options for app {AppId} in {ConfigFile}",
        "RegistryValue" => $"HKLM\\{RegistryKey}\\{ValueName}",
        "RunKey" => $"autostart {ValueName}",
        "Emulation" => $"emulation settings for {Path}",
        _ => Kind,
    };
}

/// <summary>
/// Append-only list of changes, saved after every step, so "Undo everything"
/// can put the PC back even if Game Fixer crashed halfway through.
/// </summary>
public sealed class ChangeJournal
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _file;
    private readonly ISystem _system;
    private readonly IMachineRegistry? _registry;
    public List<Change> Changes { get; private set; } = new();

    /// <summary>A damaged journal is kept as .broken for the report; undo then
    /// can't know about those changes, which is logged as an error.</summary>
    public bool WasDamaged { get; }

    public ChangeJournal(string file, ISystem system, IMachineRegistry? registry = null)
    {
        _file = file;
        _system = system;
        _registry = registry;
        try
        {
            if (File.Exists(file))
                Changes = JsonSerializer.Deserialize<List<Change>>(File.ReadAllText(file), Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            WasDamaged = true;
            AppLog.Error("journal", $"{file} unreadable; earlier changes can't be undone automatically", ex);
            try { File.Copy(file, file + ".broken", overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Add(Change c)
    {
        Changes.Add(c);
        Save();
    }

    public void Save() => AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(Changes, Options));

    public bool HasFile(string path) =>
        Changes.Any(c => c.Kind == "FileAdded" && string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reverses matching changes newest-first. Each one that works is
    /// dropped from the journal; each one that fails stays, so a later undo retries it.
    /// Returns the changes that could not be reversed.</summary>
    public List<(Change Change, Exception Error)> Undo(Func<Change, bool> which)
    {
        var failed = new List<(Change, Exception)>();
        for (int i = Changes.Count - 1; i >= 0; i--)
        {
            var c = Changes[i];
            if (!which(c)) continue;
            try
            {
                Reverse(c);
                Changes.RemoveAt(i);
                AppLog.Info("undo", $"reversed {c}");
            }
            catch (Exception ex)
            {
                failed.Add((c, ex));
                AppLog.Warn("undo", $"could not reverse {c}; kept for the next undo", ex);
            }
            Save();
        }
        return failed;
    }

    private void Reverse(Change c)
    {
        switch (c.Kind)
        {
            case "FileAdded":
                if (c.Path == null || !File.Exists(c.Path)) break;
                // Only delete files that are still ours (a game update may have replaced them).
                if (GameInspector.IsOurFile(c.Path, _system)) File.Delete(c.Path);
                else AppLog.Info("undo", $"{c.Path} is no longer ours, leaving it");
                break;
            case "LaunchOptions":
                if (c.ConfigFile == null || !File.Exists(c.ConfigFile)) break;
                var current = LaunchOptions.Get(c.ConfigFile, c.AppId);
                // If the user edited the options after us, leave their edit alone.
                if (current == c.NewValue) LaunchOptions.Set(c.ConfigFile, c.AppId, c.OldValue);
                else AppLog.Info("undo", $"launch options for {c.AppId} changed since we set them; leaving '{current}'");
                break;
            case "RegistryValue":
                if (_registry == null) throw new InvalidOperationException("registry change needs the elevated system journal");
                if (c.OldDword is int old) _registry.SetDword(c.RegistryKey!, c.ValueName!, old);
                else _registry.DeleteValue(c.RegistryKey!, c.ValueName!);
                break;
            case "RunKey":
                _system.SetAutostart(c.ValueName!, null);
                break;
            case "Emulation":
            {
                if (c.Path == null) break;
                var now = _system.GetCompatLayers(c.Path);
                if (now == c.NewValue)
                {
                    _system.SetCompatLayers(c.Path, c.OldValue);
                    break;
                }
                // Changed since (by the player or Windows): take out only the flags we added.
                var added = EmulationSettings.Tokens(c.NewValue, out _)
                    .Where(t => EmulationSettings.AllArm64Flags.Contains(t))
                    .Except(EmulationSettings.Tokens(c.OldValue, out _), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var next = EmulationSettings.Merge(now, added, Array.Empty<string>());
                if (next != now) _system.SetCompatLayers(c.Path, next);
                AppLog.Info("undo", $"emulation settings for {c.Path} changed since we set them; removed only ours ('{now}' -> '{next}')");
                break;
            }
            default:
                throw new InvalidOperationException($"unknown change kind '{c.Kind}'");
        }
    }
}

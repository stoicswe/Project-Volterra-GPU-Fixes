using System.Text.Json;
using Microsoft.Win32;
using GameFixer.Steam;

namespace GameFixer.Fixing;

/// <summary>One change Game Fixer made, with what is needed to reverse it.</summary>
public sealed class Change
{
    public string Kind { get; set; } = "";          // FileAdded | LaunchOptions | RegistryValue | RunKey
    public int AppId { get; set; }                  // 0 for changes not tied to a game
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;

    // FileAdded
    public string? Path { get; set; }

    // LaunchOptions
    public string? ConfigFile { get; set; }
    public string? OldValue { get; set; }           // null = there was no value
    public string? NewValue { get; set; }

    // RegistryValue (HKLM, 64-bit view)
    public string? RegistryKey { get; set; }
    public string? ValueName { get; set; }
    public int? OldDword { get; set; }              // null = value did not exist
}

/// <summary>
/// Append-only list of changes, saved after every step, so "Undo everything"
/// can put the PC back even if Game Fixer crashed halfway through.
/// </summary>
public sealed class ChangeJournal
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _file;
    public List<Change> Changes { get; private set; } = new();

    public ChangeJournal(string file)
    {
        _file = file;
        try
        {
            if (File.Exists(file))
                Changes = JsonSerializer.Deserialize<List<Change>>(File.ReadAllText(file), Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            AppLog.Write($"journal {file} unreadable: {ex.Message}");
            // Keep the broken file for a report instead of overwriting it.
            try { File.Copy(file, file + ".broken", overwrite: true); } catch (IOException) { }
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

    /// <summary>Reverses matching changes newest-first and drops them from the journal.
    /// Returns the number of changes that could not be reversed.</summary>
    public int Undo(Func<Change, bool> which)
    {
        int failures = 0;
        for (int i = Changes.Count - 1; i >= 0; i--)
        {
            var c = Changes[i];
            if (!which(c)) continue;
            try
            {
                Reverse(c);
                Changes.RemoveAt(i);
            }
            catch (Exception ex)
            {
                failures++;
                AppLog.Write($"undo failed for {c.Kind} {c.Path ?? c.ConfigFile ?? c.ValueName}: {ex.Message}");
            }
            Save();
        }
        return failures;
    }

    private static void Reverse(Change c)
    {
        switch (c.Kind)
        {
            case "FileAdded":
                // Only delete files that are still ours (a game update may have replaced them).
                if (c.Path != null && File.Exists(c.Path) && GameInspector.IsOurFile(c.Path))
                    File.Delete(c.Path);
                break;
            case "LaunchOptions":
                if (c.ConfigFile == null || !File.Exists(c.ConfigFile)) break;
                var current = LaunchOptions.Get(c.ConfigFile, c.AppId);
                // If the user edited the options after us, leave their edit alone.
                if (current == c.NewValue) LaunchOptions.Set(c.ConfigFile, c.AppId, c.OldValue);
                else AppLog.Write($"launch options for {c.AppId} changed since we set them; leaving '{current}'");
                break;
            case "RegistryValue":
                using (var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                            .OpenSubKey(c.RegistryKey!, writable: true))
                {
                    if (key == null) break;
                    if (c.OldDword is int old) key.SetValue(c.ValueName!, old, RegistryValueKind.DWord);
                    else key.DeleteValue(c.ValueName!, throwOnMissingValue: false);
                }
                break;
            case "RunKey":
                using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
                    run?.DeleteValue(c.ValueName!, throwOnMissingValue: false);
                break;
            default:
                throw new InvalidOperationException($"unknown change kind {c.Kind}");
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace GameFixer.Fixing;

/// <summary>
/// Machine-wide GPU timeout (TDR) settings from the design doc, section 6.
/// HKLM\System\CurrentControlSet\Control\GraphicsDrivers, REG_DWORD, reboot needed.
/// Microsoft documents these keys for testing and debugging; values are a
/// starting point [not yet tested on the Dev Kit].
/// </summary>
public static class SystemTweaks
{
    public const string KeyPath = @"System\CurrentControlSet\Control\GraphicsDrivers";

    public static readonly (string Name, int Value)[] Values =
    {
        ("TdrDelay", 8),     // default 2 s: how long the GPU may run one job before Windows resets it
        ("TdrDdiDelay", 15), // default 5 s: how long a thread may stay in the driver
    };

    public static bool IsApplied()
    {
        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(KeyPath);
        return key != null && Values.All(v => key.GetValue(v.Name) is int i && i == v.Value);
    }

    public static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>[admin] Restore point, then the registry values. Run by the installer.</summary>
    public static bool Apply()
    {
        if (!IsAdmin()) { AppLog.Write("--apply-system needs admin"); return false; }
        CreateRestorePoint("Game Fixer: before GPU timeout settings");
        var journal = new ChangeJournal(AppPaths.SystemJournalFile);
        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                   .CreateSubKey(KeyPath, writable: true);
        foreach (var (name, value) in Values)
        {
            var old = key.GetValue(name);
            if (old is int i && i == value) continue;
            // Record the original only once, so re-running the installer keeps the true original.
            if (!journal.Changes.Any(c => c.Kind == "RegistryValue" && c.ValueName == name))
                journal.Add(new Change { Kind = "RegistryValue", RegistryKey = KeyPath, ValueName = name, OldDword = old as int? });
            key.SetValue(name, value, RegistryValueKind.DWord);
            AppLog.Write($"set HKLM\\{KeyPath}\\{name} = {value} (was {old ?? "not set"})");
        }
        return true;
    }

    /// <summary>[admin] Puts the original values back.</summary>
    public static bool Undo()
    {
        if (!IsAdmin()) { AppLog.Write("--undo-system needs admin"); return false; }
        var failures = new ChangeJournal(AppPaths.SystemJournalFile).Undo(c => c.Kind == "RegistryValue");
        return failures == 0;
    }

    /// <summary>Re-runs this exe elevated with one argument; Windows shows the admin prompt.
    /// Returns false if the user said no.</summary>
    public static bool RunElevated(string argument)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, argument) { UseShellExecute = true, Verb = "runas" });
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }  // user cancelled the prompt
    }

    private static void CreateRestorePoint(string description)
    {
        // Best effort: System Restore may be off, and Windows allows one restore
        // point per 24 hours by default. Neither should stop the install.
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description '{description}' -RestorePointType MODIFY_SETTINGS\"")
            { UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p != null && !p.WaitForExit(120_000)) p.Kill();
            AppLog.Write($"restore point: exit {p?.ExitCode}");
        }
        catch (Exception ex) { AppLog.Write($"restore point skipped: {ex.Message}"); }
    }
}

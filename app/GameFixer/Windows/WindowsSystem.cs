using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using GameFixer.Fixing;
using GameFixer.Platform;
using Microsoft.Win32;

namespace GameFixer.Windows;

/// <summary>The real <see cref="ISystem"/>: registry, Steam's process, event log.</summary>
public sealed class WindowsSystem : ISystem
{
    public const string WrapperProductName = "Volterra GPU Wrapper";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? FindSteamDir()
    {
        var path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                   ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string
                   ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string;
        if (path == null) return null;
        path = path.Replace('/', '\\');
        return Directory.Exists(path) ? path : null;
    }

    public bool IsSteamRunning() => Process.GetProcessesByName("steam").Length > 0;

    public bool ShutdownSteam(string steamDir, TimeSpan timeout)
    {
        if (!IsSteamRunning()) return true;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(steamDir, "steam.exe"), "-shutdown") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            AppLog.Warn("steam", "steam.exe -shutdown failed", ex);
        }
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsSteamRunning()) return true;
            Thread.Sleep(500);
        }
        return !IsSteamRunning();
    }

    public void StartSteam(string steamDir) =>
        Process.Start(new ProcessStartInfo(Path.Combine(steamDir, "steam.exe")) { UseShellExecute = true });

    public string? GetAutostart(string name)
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        return run?.GetValue(name) as string;
    }

    public void SetAutostart(string name, string? command)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (command == null) run.DeleteValue(name, throwOnMissingValue: false);
        else run.SetValue(name, command);
    }

    public string? GetCompatLayers(string exePath)
    {
        using var layers = Registry.CurrentUser.OpenSubKey(EmulationSettings.LayersKey);
        return layers?.GetValue(exePath) as string;
    }

    public void SetCompatLayers(string exePath, string? value)
    {
        using var layers = Registry.CurrentUser.CreateSubKey(EmulationSettings.LayersKey);
        if (value == null) layers.DeleteValue(exePath, throwOnMissingValue: false);
        else layers.SetValue(exePath, value, RegistryValueKind.String);
    }

    public bool IsWrapperBinary(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).ProductName == WrapperProductName; }
        catch (FileNotFoundException) { return false; }
    }

    public bool GpuResetSince(DateTime utc)
    {
        var q = new EventLogQuery("System", PathType.LogName,
            $"*[System[Provider[@Name='Display'] and (EventID=4101) and TimeCreated[@SystemTime>='{utc:yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
        using var reader = new EventLogReader(q);
        using var ev = reader.ReadEvent();
        return ev != null;
    }

    // GetTickCount64 counts from the last cold start and keeps counting through
    // sleep and Fast Startup; a crash or forced power-off always resets it.
    public DateTime? LastBootUtc => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public IReadOnlyList<SystemCrashEvent> SystemCrashesSince(DateTime utc)
    {
        var q = new EventLogQuery("System", PathType.LogName,
            "*[System[(" +
            "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
            "(Provider[@Name='EventLog'] and EventID=6008) or " +
            "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001)" +
            $") and TimeCreated[@SystemTime>='{utc:yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
        var list = new List<SystemCrashEvent>();
        using var reader = new EventLogReader(q);
        for (var ev = reader.ReadEvent(); ev != null && list.Count < 50; ev = reader.ReadEvent())
        {
            using (ev)
            {
                var time = ev.TimeCreated?.ToUniversalTime() ?? utc;
                uint code = 0;
                try
                {
                    // Kernel-Power 41: BugcheckCode is the first data field (a number).
                    // BugCheck 1001: the first field is text like "0x00000116 (0x..., ...)".
                    var first = ev.Properties.Count > 0 ? ev.Properties[0].Value : null;
                    if (ev.Id == 41 && first != null) code = Convert.ToUInt32(first);
                    else if (ev.Id == 1001 && first is string s && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        code = Convert.ToUInt32(s[2..].Split(' ', '(')[0], 16);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException) { }
                var source = ev.Id switch
                {
                    41 => "Kernel-Power 41 (rebooted without shutting down)",
                    6008 => "EventLog 6008 (unexpected shutdown)",
                    _ => "BugCheck 1001 (Windows stopped with an error)",
                };
                list.Add(new SystemCrashEvent(time, source, code));
            }
        }
        return list.OrderBy(e => e.TimeUtc).ToList();
    }

    public bool CreateRestorePoint(string description)
    {
        // Best effort: System Restore may be off, and Windows allows one restore
        // point per 24 hours by default.
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description '{description.Replace("'", "")}' -RestorePointType MODIFY_SETTINGS\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi);
        if (p == null) return false;
        if (!p.WaitForExit(120_000)) { p.Kill(); return false; }
        return p.ExitCode == 0;
    }

    public bool IsAdmin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public string? CurrentExe => Environment.ProcessPath;

    public void StartWatcher()
    {
        if (CurrentExe is { } exe) Process.Start(new ProcessStartInfo(exe, "--watch") { UseShellExecute = false });
    }

    public void StopWatcher()
    {
        // The watcher listens for this event and exits cleanly.
        if (EventWaitHandle.TryOpenExisting(CrashWatcher.StopEventName, out var ev))
            using (ev) ev.Set();
    }

    /// <summary>Re-runs this exe elevated with one argument; Windows shows the admin prompt.
    /// Returns the exit code, or null if the player said no.</summary>
    public static int? RunElevated(string argument)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, argument) { UseShellExecute = true, Verb = "runas" });
            if (p == null) return null;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception) { return null; }  // cancelled the prompt
    }
}

/// <summary>HKLM, 64-bit view.</summary>
public sealed class WindowsMachineRegistry : IMachineRegistry
{
    private static RegistryKey Hklm => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    public int? GetDword(string key, string name)
    {
        using var k = Hklm.OpenSubKey(key);
        return k?.GetValue(name) is int i ? i : null;
    }

    public void SetDword(string key, string name, int value)
    {
        using var k = Hklm.CreateSubKey(key, writable: true);
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    public void DeleteValue(string key, string name)
    {
        using var k = Hklm.OpenSubKey(key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    public bool KeyExists(string key)
    {
        using var k = Hklm.OpenSubKey(key);
        return k != null;
    }

    public void DeleteKey(string key) => Hklm.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
}

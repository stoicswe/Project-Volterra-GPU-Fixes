namespace GameFixer.Platform;

/// <summary>
/// Everything Game Fixer needs from Windows, Steam's process, or the registry.
/// The app uses WindowsSystem; tests use a fake so every success and failure
/// path can be exercised without a real PC, Steam, or admin rights.
/// </summary>
public interface ISystem
{
    /// <summary>Steam's install folder, or null when Steam isn't installed.</summary>
    string? FindSteamDir();

    bool IsSteamRunning();

    /// <summary>Asks Steam to exit and waits. False if it is still running after the timeout.</summary>
    bool ShutdownSteam(string steamDir, TimeSpan timeout);

    void StartSteam(string steamDir);

    /// <summary>Per-user "run at login" entry (HKCU Run). Null removes it.</summary>
    string? GetAutostart(string name);
    void SetAutostart(string name, string? command);

    /// <summary>Per-user compatibility layers for one exe (HKCU ...\AppCompatFlags\Layers,
    /// value name = exe path), which hold the Windows on Arm emulation settings.
    /// Null when there is no value. Setting null deletes the value.</summary>
    string? GetCompatLayers(string exePath);
    void SetCompatLayers(string exePath, string? value);

    /// <summary>True when the file's version resource says it is one of our proxy DLLs.</summary>
    bool IsWrapperBinary(string path);

    /// <summary>Has Windows logged a GPU reset (System log, Display, event 4101) since then?
    /// May throw if the event log can't be read.</summary>
    bool GpuResetSince(DateTime utc);

    /// <summary>Best effort. False when System Restore is off or rate-limited.</summary>
    bool CreateRestorePoint(string description);

    bool IsAdmin { get; }

    /// <summary>Full path of GameFixer.exe, for autostart and elevation.</summary>
    string? CurrentExe { get; }

    void StartWatcher();
    void StopWatcher();
}

/// <summary>HKEY_LOCAL_MACHINE, 64-bit view, DWORD values only.</summary>
public interface IMachineRegistry
{
    int? GetDword(string key, string name);
    void SetDword(string key, string name, int value);
    void DeleteValue(string key, string name);
    bool KeyExists(string key);
    /// <summary>Deletes the key and everything under it; nothing if it is missing.</summary>
    void DeleteKey(string key);
}

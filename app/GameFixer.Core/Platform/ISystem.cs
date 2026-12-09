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

    /// <summary>When Windows last started from cold (not counting sleep or Fast
    /// Startup resumes). A crash or forced power-off always means a cold start.
    /// Null if unknown.</summary>
    DateTime? LastBootUtc { get; }

    /// <summary>Signs in the System log that Windows went down without shutting
    /// down properly since then: Kernel-Power 41, EventLog 6008 and BugCheck 1001,
    /// oldest first. May throw if the event log can't be read.</summary>
    IReadOnlyList<SystemCrashEvent> SystemCrashesSince(DateTime utc);

    /// <summary>Best effort. False when System Restore is off or rate-limited.</summary>
    bool CreateRestorePoint(string description);

    bool IsAdmin { get; }

    /// <summary>Full path of GameFixer.exe, for autostart and elevation.</summary>
    string? CurrentExe { get; }

    void StartWatcher();
    void StopWatcher();
}

/// <summary>One "Windows went down" event. <paramref name="BugcheckCode"/> is 0 when
/// Windows recorded no stop code (hard freeze, power button, power loss).</summary>
public sealed record SystemCrashEvent(DateTime TimeUtc, string Source, uint BugcheckCode)
{
    /// <summary>Stop codes seen with graphics-driver crashes, and the common others.</summary>
    public static readonly IReadOnlyDictionary<uint, string> Names = new Dictionary<uint, string>
    {
        [0x0A] = "IRQL_NOT_LESS_OR_EQUAL",
        [0x1A] = "MEMORY_MANAGEMENT",
        [0x1E] = "KMODE_EXCEPTION_NOT_HANDLED",
        [0x3B] = "SYSTEM_SERVICE_EXCEPTION",
        [0x50] = "PAGE_FAULT_IN_NONPAGED_AREA",
        [0x7E] = "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED",
        [0x9F] = "DRIVER_POWER_STATE_FAILURE",
        [0xD1] = "DRIVER_IRQL_NOT_LESS_OR_EQUAL",
        [0xEF] = "CRITICAL_PROCESS_DIED",
        [0x10E] = "VIDEO_MEMORY_MANAGEMENT_INTERNAL",
        [0x113] = "VIDEO_DXGKRNL_FATAL_ERROR",
        [0x116] = "VIDEO_TDR_FAILURE",
        [0x117] = "VIDEO_TDR_TIMEOUT_DETECTED",
        [0x119] = "VIDEO_SCHEDULER_INTERNAL_ERROR",
        [0x133] = "DPC_WATCHDOG_VIOLATION",
        [0x139] = "KERNEL_SECURITY_CHECK_FAILURE",
        [0x141] = "VIDEO_ENGINE_TIMEOUT_DETECTED",
        [0x15F] = "CONNECTED_STANDBY_WATCHDOG_TIMEOUT_LIVEDUMP",
    };

    /// <summary>Stop codes that point at the graphics stack (dxgkrnl or the GPU driver).</summary>
    public bool IsGraphics => BugcheckCode is 0x10E or 0x113 or 0x116 or 0x117 or 0x119 or 0x141;

    public string Describe() => BugcheckCode == 0
        ? $"{Source}: no stop code (the PC froze or lost power)"
        : $"{Source}: stop code 0x{BugcheckCode:X} {Names.GetValueOrDefault(BugcheckCode, "")}".TrimEnd();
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

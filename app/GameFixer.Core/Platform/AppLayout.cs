namespace GameFixer.Platform;

/// <summary>Where Game Fixer reads and writes. Tests point this at a temp folder.</summary>
public sealed class AppLayout
{
    public string InstallDir { get; }
    public string DataDir { get; }
    public string SystemDataDir { get; }

    public AppLayout(string installDir, string dataDir, string systemDataDir)
    {
        InstallDir = installDir;
        DataDir = dataDir;
        SystemDataDir = systemDataDir;
    }

    /// <summary>Install folder next to the exe, %LOCALAPPDATA%\GameFixer, %ProgramData%\GameFixer.</summary>
    public static AppLayout Default() => new(
        AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameFixer"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameFixer"));

    public string WrapperPayloadDir => Path.Combine(InstallDir, "payload", "wrapper");
    public string ProfilesDir => Path.Combine(InstallDir, "profiles");

    /// <summary>Written by the wrapper DLLs: %LOCALAPPDATA%\GameFixer\logs\&lt;exe name&gt;\ (see wrapper/common/gw.cpp).</summary>
    public string WrapperLogsDir => Path.Combine(DataDir, "logs");
    public string WrapperLogDirFor(string exePath) => Path.Combine(WrapperLogsDir, Path.GetFileNameWithoutExtension(exePath));

    public string StateFile => Path.Combine(Ensure(DataDir), "state.json");
    public string UserJournalFile => Path.Combine(Ensure(DataDir), "changes.json");
    public string AppLogFile => Path.Combine(Ensure(DataDir), "gamefixer.log");
    /// <summary>Games the watcher saw start and not yet end (see RunTracker).</summary>
    public string RunningFile => Path.Combine(Ensure(DataDir), "running.json");

    /// <summary>Registry changes are journaled machine-wide: the elevated process
    /// may run as a different Windows account than the player.</summary>
    public string SystemJournalFile => Path.Combine(Ensure(SystemDataDir), "system-changes.json");

    private static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}

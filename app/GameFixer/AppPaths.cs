namespace GameFixer;

/// <summary>Where Game Fixer keeps its files.</summary>
public static class AppPaths
{
    /// <summary>Install folder (Program Files\Game Fixer). Read-only for the app.</summary>
    public static string InstallDir => AppContext.BaseDirectory;

    /// <summary>Proxy DLLs shipped with the installer.</summary>
    public static string WrapperPayloadDir => Path.Combine(InstallDir, "payload", "wrapper");

    /// <summary>Bundled per-game profiles.</summary>
    public static string ProfilesDir => Path.Combine(InstallDir, "profiles");

    /// <summary>Per-user state: %LOCALAPPDATA%\GameFixer.</summary>
    public static string UserDataDir
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameFixer");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Logs written by the wrapper DLLs (see wrapper/common/gw.cpp).</summary>
    public static string WrapperLogsDir => Path.Combine(UserDataDir, "logs");

    public static string StateFile => Path.Combine(UserDataDir, "state.json");
    public static string UserJournalFile => Path.Combine(UserDataDir, "changes.json");
    public static string AppLogFile => Path.Combine(UserDataDir, "gamefixer.log");

    /// <summary>Machine-wide changes (registry) are journaled here, because the
    /// elevated process may run as a different account than the user.</summary>
    public static string SystemJournalFile
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameFixer");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "system-changes.json");
        }
    }
}

/// <summary>Plain text log for the app itself, included in reports.</summary>
public static class AppLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
                File.AppendAllText(AppPaths.AppLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException) { /* logging must never break the app */ }
        catch (UnauthorizedAccessException) { }
    }
}

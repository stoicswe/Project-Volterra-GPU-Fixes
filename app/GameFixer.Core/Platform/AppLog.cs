namespace GameFixer.Platform;

public enum LogLevel { Info, Warn, Error }

/// <summary>
/// Detailed log for whoever supports the player (gamefixer.log, included in
/// "Save a report"). The player never reads this; they get plain sentences
/// from <see cref="Fixing.Outcome"/> instead.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string? _file;

    /// <summary>Raised for every line. Tests subscribe to check what was logged.</summary>
    public static event Action<LogLevel, string, string>? Written;

    public static void Configure(string? file)
    {
        lock (Gate) _file = file;
    }

    public static void Info(string area, string message) => Write(LogLevel.Info, area, message, null);
    public static void Warn(string area, string message, Exception? ex = null) => Write(LogLevel.Warn, area, message, ex);
    public static void Error(string area, string message, Exception? ex = null) => Write(LogLevel.Error, area, message, ex);

    public static string Describe(Exception ex) =>
        $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";

    private static void Write(LogLevel level, string area, string message, Exception? ex)
    {
        var text = ex == null ? message : $"{message} | {Describe(ex)}";
        Written?.Invoke(level, area, text);
        string? file;
        lock (Gate) file = _file;
        if (file == null) return;
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level.ToString().ToUpperInvariant(),-5} [{area}] {text}{Environment.NewLine}";
            lock (Gate) File.AppendAllText(file, line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never take the app down.
        }
    }
}

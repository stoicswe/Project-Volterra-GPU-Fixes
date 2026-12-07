using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>Why something didn't fully work. Each one has a plain sentence for
/// the player (<see cref="UserText"/>) and a detailed line in gamefixer.log.</summary>
public enum Problem
{
    // The fix is still on, with less protection ("Note").
    NotX64,
    AntiCheat,
    AnotherMod,
    WrapperTurnedOff,

    // Something failed ("Failure").
    ExeNotFound,
    WrapperPayloadMissing,
    FilesInUse,
    NoPermission,
    DiskError,
    SteamNotFound,
    SteamWouldNotClose,
    SteamConfigUnrecognized,
    SteamConfigUnreadable,
    NoStrongerFix,
    UndoIncomplete,
    NotAdmin,
    RegistryError,
    ReportFailed,
    EmulationNotChanged,
}

public enum Severity { Note, Failure }

public sealed record Issue(Problem Problem, Severity Severity, string UserMessage, string Detail);

/// <summary>Result of one action: what went wrong (if anything), in both the
/// player's words and the log's.</summary>
public sealed class Outcome
{
    private readonly List<Issue> _issues = new();
    public IReadOnlyList<Issue> Issues => _issues;

    public bool Ok => _issues.All(i => i.Severity == Severity.Note);
    public bool Has(Problem p) => _issues.Any(i => i.Problem == p);

    public static Outcome Success() => new();

    public Outcome Add(Problem problem, string game, string detail, Exception? ex = null)
    {
        var severity = problem <= Problem.WrapperTurnedOff ? Severity.Note : Severity.Failure;
        var issue = new Issue(problem, severity, UserText.For(problem, game), ex == null ? detail : $"{detail} | {AppLog.Describe(ex)}");
        // Same problem for the same game is reported once.
        if (!_issues.Any(i => i.Problem == problem && i.UserMessage == issue.UserMessage)) _issues.Add(issue);
        if (severity == Severity.Failure) AppLog.Warn("outcome", $"{problem} ({game}): {issue.Detail}");
        else AppLog.Info("outcome", $"{problem} ({game}): {issue.Detail}");
        return this;
    }

    public Outcome Merge(Outcome other)
    {
        foreach (var i in other._issues)
            if (!_issues.Contains(i)) _issues.Add(i);
        return this;
    }

    /// <summary>What to show the player. Empty when there is nothing to say.</summary>
    public string UserSummary => string.Join("\n\n", _issues.Select(i => i.UserMessage).Distinct());
}

/// <summary>Every sentence the player can see about a problem. Kept in one place
/// so the wording stays plain and consistent.</summary>
public static class UserText
{
    public static string For(Problem p, string game) => p switch
    {
        Problem.NotX64 => $"{game}: only the launch options can be used for this game, so protection is limited.",
        Problem.AntiCheat => $"{game} uses anti-cheat, so only the launch options are used. Crash protection stays off to avoid getting blocked.",
        Problem.AnotherMod => $"{game} already has another graphics mod installed, so Game Fixer left it alone and only uses the launch options.",
        Problem.WrapperTurnedOff => $"Game Fixer's crash protection stopped {game} from starting, so it was turned off for this game. The launch options are still on.",
        Problem.ExeNotFound => $"Game Fixer couldn't find the program file for {game}. Try \"Verify integrity of game files\" in Steam, then open Game Fixer again.",
        Problem.WrapperPayloadMissing => "Some of Game Fixer's own files are missing. Reinstall Game Fixer.",
        Problem.FilesInUse => $"{game} seems to be running. Close it, then try again.",
        Problem.NoPermission => $"Windows didn't let Game Fixer change {game}'s folder. Restart the PC and try again.",
        Problem.DiskError => $"Game Fixer couldn't write to {game}'s folder. Check that the drive isn't full, then try again.",
        Problem.SteamNotFound => "Steam isn't installed on this PC, so there are no games to fix yet.",
        Problem.SteamWouldNotClose => "Steam didn't close, so the fix isn't finished. Close Steam yourself (Steam menu, Exit), then open Game Fixer again.",
        Problem.SteamConfigUnrecognized => $"Steam's settings file looks different than expected, so Game Fixer didn't change the launch options for {game}. Everything else is still on.",
        Problem.SteamConfigUnreadable => $"Game Fixer couldn't read Steam's settings for {game}. Restart Steam and try again.",
        Problem.NoStrongerFix => $"{game} still crashes with the strongest fix. It isn't supported yet. Press \"Save a report\" and send the file.",
        Problem.UndoIncomplete => "Most changes were undone, but a few could not be. Close all games and press \"Undo everything\" again.",
        Problem.NotAdmin => "Windows needs permission for this step. Say Yes when Windows asks.",
        Problem.RegistryError => "Windows didn't accept the GPU timeout setting. Restart the PC and try again.",
        Problem.EmulationNotChanged => $"Windows didn't let Game Fixer change the emulation settings for {game}. The rest of the fix is on. Restart the PC and try again.",
        Problem.ReportFailed => "The report couldn't be saved. Check that the Desktop isn't full, then try again.",
        _ => $"Something went wrong with {game}.",
    };

    /// <summary>Maps a file-system exception to the problem the player can act on.</summary>
    public static Problem ForFileError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => Problem.NoPermission,
        // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION: the game has the file open.
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => Problem.FilesInUse,
        _ => Problem.DiskError,
    };
}

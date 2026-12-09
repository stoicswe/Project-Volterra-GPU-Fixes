using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>A per-game profile from the profiles folder (see profiles/*.json).</summary>
public sealed class Profile
{
    public int Schema { get; set; } = 1;
    public string Name { get; set; } = "";
    public List<int> SteamAppIds { get; set; } = new();
    public string Engine { get; set; } = "other";
    public string Notes { get; set; } = "";
    public List<ProfileLevel> Levels { get; set; } = new();

    [JsonIgnore] public string FileName { get; set; } = "";
    public int MaxLevel => Levels.Count;
    public ProfileLevel Level(int level) => Levels[Math.Clamp(level, 1, Levels.Count) - 1];

    /// <summary>First software-rendering level above <paramref name="level"/>, or null.</summary>
    public int? SoftwareLevelAbove(int level)
    {
        for (int i = level + 1; i <= Levels.Count; i++)
            if (Level(i).IsSoftware) return i;
        return null;
    }
}

public sealed class ProfileLevel
{
    public string Label { get; set; } = "";
    public string LaunchOptions { get; set; } = "";
    public bool InstallWrapper { get; set; } = true;
    /// <summary>Windows on Arm emulation preset for the game exe ("", "safe", "strict";
    /// see <see cref="EmulationSettings"/>). Works for 32-bit games too.</summary>
    public string Emulation { get; set; } = "";
    /// <summary>Written as gpuwrap.json next to the game exe (plus profile/level keys).</summary>
    public JsonObject? Wrapper { get; set; }

    /// <summary>The level draws on the CPU (wrapper rule softwareGpu), so it can't
    /// crash the graphics driver or the PC.</summary>
    [JsonIgnore]
    public bool IsSoftware => InstallWrapper && Wrapper?["rules"]?["softwareGpu"] is JsonValue v
                              && v.TryGetValue<bool>(out var on) && on;
}

/// <summary>A game Game Fixer found on this PC.</summary>
public sealed class GameInfo
{
    public required int AppId { get; init; }
    public required string Name { get; init; }
    public required string InstallDir { get; init; }
    public string? ExePath { get; set; }
    public bool IsUnity { get; set; }
    /// <summary>The exe is an Unreal Engine game (Binaries\Win64 layout).</summary>
    public bool IsUnreal { get; set; }
    public bool IsX64 { get; set; }
    public ushort ExeMachine { get; set; }
    public string? AntiCheat { get; set; }
    /// <summary>Another mod's dxgi/d3d11/d3d12.dll is already in the game folder.</summary>
    public string? ForeignProxy { get; set; }
    public string? UnityCompany { get; set; }
    public string? UnityProduct { get; set; }
}

/// <summary>What Game Fixer remembers per game (state.json).</summary>
public sealed class GameState
{
    public bool Enabled { get; set; }
    public int Level { get; set; } = 1;
    /// <summary>The user flipped the switch themselves; don't auto-enable again.</summary>
    public bool UserChoseSetting { get; set; }
    public bool Unsupported { get; set; }
    public DateTime? LastCrashUtc { get; set; }
    public string? LastCrashReason { get; set; }
    public int CrashesAtCurrentLevel { get; set; }
    /// <summary>Times the whole PC went down while this game ran.</summary>
    public int SystemCrashes { get; set; }
    /// <summary>Lowest fix level at which the whole PC went down. Automatic
    /// escalation stays below it; the player can still go higher by hand.</summary>
    public int? SystemCrashLevel { get; set; }
    /// <summary>The wrapper DLLs stopped this game from starting; use launch options only.</summary>
    public bool WrapperDisabled { get; set; }
    public string? WrapperDisabledReason { get; set; }
    /// <summary>The last failed run, so "Save the logs" still works after the notification is gone.</summary>
    public FailureRecord? LastFailure { get; set; }
}

public sealed class FailureRecord
{
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public int? ExitCode { get; set; }
    public string Title { get; set; } = "";
    public FailureKind Kind { get; set; }
    public bool Crashed { get; set; }
    public bool WrapperSuspect { get; set; }
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class AppState
{
    public Dictionary<int, GameState> Games { get; set; } = new();
    public bool AutoEscalate { get; set; } = true;
    /// <summary>Switch on games that have their own profile the first time they are seen.
    /// Turned off by "Undo everything" so undone games stay undone.</summary>
    public bool AutoEnableKnownGames { get; set; } = true;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Loads state.json. A damaged file is kept as state.json.broken (for the
    /// report) and Game Fixer starts fresh instead of failing.</summary>
    public static AppState Load(string file)
    {
        try
        {
            if (File.Exists(file))
                return JsonSerializer.Deserialize<AppState>(File.ReadAllText(file), Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Warn("state", $"{file} unreadable, starting fresh", ex);
            try { File.Copy(file, file + ".broken", overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new AppState();
    }

    public void Save(string file) => AtomicFile.WriteAllText(file, JsonSerializer.Serialize(this, Options));

    public GameState For(int appId)
    {
        if (!Games.TryGetValue(appId, out var s)) Games[appId] = s = new GameState();
        return s;
    }
}

public static class AtomicFile
{
    /// <summary>Write to a temp file then swap it in, so a crash mid-write never
    /// leaves a half-written state or journal file.</summary>
    public static void WriteAllText(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}

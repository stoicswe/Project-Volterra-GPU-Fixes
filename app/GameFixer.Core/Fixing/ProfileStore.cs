using System.Text.Json;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>Loads the bundled profiles (profiles\*.json in the install folder).
/// A broken profile is skipped and logged; its game falls back to the default
/// profile instead of losing its fix.</summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<int, Profile> _byAppId = new();
    private Profile _unityDefault = Fallback("Unity game (default)", "-force-d3d11");
    private Profile _genericDefault = Fallback("Other game (default)", "");
    private Profile? _unrealDefault;

    public IReadOnlyCollection<Profile> Loaded => _byAppId.Values.Distinct().ToList();

    public ProfileStore(string dir)
    {
        if (!Directory.Exists(dir))
        {
            AppLog.Warn("profiles", $"{dir} not found; using built-in defaults only");
            return;
        }
        foreach (var file in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var p = JsonSerializer.Deserialize<Profile>(File.ReadAllText(file), Options);
                var problem = Validate(p);
                if (problem != null)
                {
                    AppLog.Warn("profiles", $"{file} skipped: {problem}");
                    continue;
                }
                p!.FileName = Path.GetFileName(file);
                if (p.FileName.Equals("default-unity.json", StringComparison.OrdinalIgnoreCase)) _unityDefault = p;
                else if (p.FileName.Equals("default-generic.json", StringComparison.OrdinalIgnoreCase)) _genericDefault = p;
                else if (p.FileName.Equals("default-unreal.json", StringComparison.OrdinalIgnoreCase)) _unrealDefault = p;
                foreach (var id in p.SteamAppIds)
                {
                    if (_byAppId.TryGetValue(id, out var other))
                        AppLog.Warn("profiles", $"app {id} is in both {other.FileName} and {p.FileName}; using {p.FileName}");
                    _byAppId[id] = p;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                AppLog.Warn("profiles", $"{file} skipped", ex);
            }
        }
        AppLog.Info("profiles", $"loaded profiles for {_byAppId.Count} game(s)");
    }

    internal static string? Validate(Profile? p)
    {
        if (p == null) return "empty file";
        if (p.Levels.Count == 0) return "no levels";
        for (int i = 0; i < p.Levels.Count; i++)
        {
            var l = p.Levels[i];
            if (l == null) return $"level {i + 1} is empty";
            l.LaunchOptions ??= "";
            l.Label ??= $"Level {i + 1}";
            if (l.LaunchOptions.Contains('"')) return $"level {i + 1}: quotes are not allowed in launch options";
            l.Emulation ??= "";
            try { EmulationSettings.FlagsFor(l.Emulation); }
            catch (ArgumentException ex) { return $"level {i + 1}: {ex.Message}"; }
        }
        return null;
    }

    public bool HasOwnProfile(int appId) => _byAppId.ContainsKey(appId);

    public Profile For(GameInfo g) =>
        _byAppId.TryGetValue(g.AppId, out var p) ? p
        : g.IsUnity ? _unityDefault
        : g.IsUnreal && _unrealDefault != null ? _unrealDefault
        : _genericDefault;

    private static Profile Fallback(string name, string launch) => new()
    {
        Name = name,
        Levels = { new ProfileLevel { Label = "Basic fix", LaunchOptions = launch, InstallWrapper = true } },
    };
}

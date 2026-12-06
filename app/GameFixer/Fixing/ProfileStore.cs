using System.Text.Json;

namespace GameFixer.Fixing;

/// <summary>Loads the bundled profiles (profiles\*.json in the install folder).</summary>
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

    public ProfileStore(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var p = JsonSerializer.Deserialize<Profile>(File.ReadAllText(file), Options);
                if (p == null || p.Levels.Count == 0) continue;
                p.FileName = Path.GetFileName(file);
                if (p.FileName.Equals("default-unity.json", StringComparison.OrdinalIgnoreCase)) _unityDefault = p;
                else if (p.FileName.Equals("default-generic.json", StringComparison.OrdinalIgnoreCase)) _genericDefault = p;
                foreach (var id in p.SteamAppIds) _byAppId[id] = p;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                AppLog.Write($"profile {file} skipped: {ex.Message}");
            }
        }
    }

    public bool HasOwnProfile(int appId) => _byAppId.ContainsKey(appId);

    public Profile For(GameInfo g) =>
        _byAppId.TryGetValue(g.AppId, out var p) ? p : g.IsUnity ? _unityDefault : _genericDefault;

    private static Profile Fallback(string name, string launch) => new()
    {
        Name = name,
        Levels = { new ProfileLevel { Label = "Basic fix", LaunchOptions = launch, InstallWrapper = true } },
    };
}

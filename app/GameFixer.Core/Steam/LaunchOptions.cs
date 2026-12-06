using GameFixer.Fixing;

namespace GameFixer.Steam;

/// <summary>
/// Reads and writes per-game launch options in Steam's localconfig.vdf
/// (Steam\userdata\&lt;account&gt;\config\localconfig.vdf, under
/// UserLocalConfigStore/Software/Valve/Steam/apps/&lt;appid&gt;/LaunchOptions).
///
/// Steam must be closed while this runs, or it overwrites the file on exit.
/// This is not an official Steam interface. [untested against the current
/// Steam client; the format has been stable for years]
/// </summary>
public static class LaunchOptions
{
    public static IEnumerable<string> ConfigFiles(string steamDir)
    {
        var userdata = Path.Combine(steamDir, "userdata");
        if (!Directory.Exists(userdata)) yield break;
        foreach (var user in Directory.EnumerateDirectories(userdata))
        {
            var f = Path.Combine(user, "config", "localconfig.vdf");
            if (File.Exists(f)) yield return f;
        }
    }

    private static VdfObject? AppsNode(VdfObject root, bool create)
    {
        var steam = root.Path("UserLocalConfigStore", "Software", "Valve", "Steam");
        if (steam == null) return null;
        return create ? steam.GetOrAddObject("apps") : steam.GetObject("apps");
    }

    /// <summary>Current value, or null when the game has none set.</summary>
    public static string? Get(string configFile, int appId)
    {
        var root = Vdf.Load(configFile);
        return AppsNode(root, false)?.GetObject(appId.ToString())?.GetString("LaunchOptions");
    }

    /// <summary>Sets (or, with null, removes) the value. Refuses to write a file
    /// it could not round-trip exactly, so an unexpected format is never damaged.</summary>
    public static void Set(string configFile, int appId, string? value)
    {
        var original = File.ReadAllText(configFile);
        var root = Vdf.Parse(original);
        if (Normalize(Vdf.Serialize(root)) != Normalize(original))
            throw new InvalidDataException($"{configFile}: format not recognised, not changing it");

        var apps = AppsNode(root, create: true) ?? throw new InvalidDataException($"{configFile}: no Steam section");
        var app = apps.GetOrAddObject(appId.ToString());
        if (value == null) app.Remove("LaunchOptions");
        else app.SetString("LaunchOptions", value);

        var backup = configFile + ".gamefixer-backup";
        if (!File.Exists(backup)) File.Copy(configFile, backup);  // first-ever original, kept for safety
        AtomicFile.WriteAllText(configFile, Vdf.Serialize(root));
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").TrimEnd();

    /// <summary>Adds our flags in front of the user's own, without duplicates.</summary>
    public static string Combine(string ours, string? existing)
    {
        var have = (existing ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var add = ours.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Flags like "-gpuCulling false" take a value; treat "-flag value" pairs as one unit.
        var units = new List<string>();
        for (int i = 0; i < add.Length; i++)
        {
            if (i + 1 < add.Length && !add[i + 1].StartsWith('-')) { units.Add(add[i] + " " + add[i + 1]); i++; }
            else units.Add(add[i]);
        }
        var existingText = " " + string.Join(' ', have) + " ";
        var missing = units.Where(u => !existingText.Contains(" " + u.Split(' ')[0] + " ", StringComparison.OrdinalIgnoreCase));
        // With Steam's "%command%" syntax, game arguments must come after it.
        if (have.Any(h => h.Equals("%command%", StringComparison.OrdinalIgnoreCase)))
            return string.Join(' ', have.Concat(missing)).Trim();
        return string.Join(' ', missing.Concat(have)).Trim();
    }
}

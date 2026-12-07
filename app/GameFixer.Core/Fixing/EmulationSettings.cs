namespace GameFixer.Fixing;

/// <summary>
/// Windows on Arm per-program x64/x86 emulation (Prism) settings: the same ones as
/// the game exe's Properties > Compatibility > "Change emulation settings" page.
///
/// Windows keeps them as compatibility layers in
/// HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers,
/// value name = full exe path, data = "~ FLAG FLAG ...". The flag names come from
/// acppage.dll and were confirmed against the real dialog by the MIT-licensed
/// AtomicGaryBusey/Windows-on-ARM-Tools project, including on an 8cx Gen 3.
/// Microsoft documents what each setting does at
/// learn.microsoft.com/windows/arm/apps-on-arm-program-compat-troubleshooter.
///
/// The value also holds settings that have nothing to do with us (run as admin,
/// DPI, Windows XP mode...). We only ever add or remove the ARM64 flags below and
/// keep everything else as it was. If the player already picked emulation
/// settings themselves (any ARM64 flag we didn't write), we leave the value alone.
/// </summary>
public static class EmulationSettings
{
    public const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    /// <summary>Profile preset names -> flags. "strict" is the top of Microsoft's
    /// Default/Safe/Strict/Very strict list in effect (probes found Very strict
    /// identical to Strict), plus "Strict multi-core operation", which adds memory
    /// barriers for games whose threads race under the fast default.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Presets =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = Array.Empty<string>(),
            // Safe emulation: turns off hybrid (CHPE) system DLLs for 32-bit games.
            ["safe"] = new[] { "ARM64SAFEEMULATION" },
            // Strict execution (also strict self-modifying code) + strict multi-core barriers.
            ["strict"] = new[] { "ARM64STRICTEXECUTION", "ARM64BARRIERSX87_SIMD_ATOMIC" },
        };

    /// <summary>Every flag on the emulation settings page. Any of these in the value
    /// that we didn't write means the player chose settings themselves.</summary>
    public static readonly HashSet<string> AllArm64Flags = new(StringComparer.OrdinalIgnoreCase)
    {
        "ARM64SAFEEMULATION", "ARM64STRICTEXECUTION", "ARM64VERYSTRICTEXECUTION",
        "ARM64BARRIERSX87_SIMD_ATOMIC", "ARM64BARRIERSSTRINGSTORES", "ARM64SINGLECORESPECIFIC",
        "ARM64FORCEX86ONLY", "ARM64SHOWAVX", "ARM64HIDEAVX", "ARM64JITCACHEDISABLED",
        "ARM64CHPEDISABLED", "ARM64ENABLESTRONGFLOAT", "ARM64MISCLIGHTWEIGHTFIXES",
        "ARM64INTERNALSELFMODRESTRICTED", "ARM64FASTSELFMODDISABLED",
    };

    /// <summary>Flags for a profile's "emulation" value. Null or empty means
    /// "default" (no flags). An unknown name throws, so a typo in a profile is
    /// caught by ProfileStore instead of silently doing nothing.</summary>
    public static string[] FlagsFor(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return Array.Empty<string>();
        if (Presets.TryGetValue(preset.Trim(), out var flags)) return flags;
        throw new ArgumentException($"unknown emulation preset '{preset}' (use {string.Join(", ", Presets.Keys)})");
    }

    /// <summary>Splits a Layers value into its tokens without the leading "~" marker.
    /// Returns whether the "~" marker was present.</summary>
    public static List<string> Tokens(string? value, out bool tilde)
    {
        tilde = false;
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return list;
        foreach (var t in value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (t == "~") { tilde = true; continue; }
            list.Add(t);
        }
        return list;
    }

    /// <summary>True when the value holds emulation settings that aren't exactly ours.</summary>
    public static bool HasForeignArm64Flags(string? current, IEnumerable<string> ours)
    {
        var mine = new HashSet<string>(ours, StringComparer.OrdinalIgnoreCase);
        return Tokens(current, out _).Any(t => AllArm64Flags.Contains(t) && !mine.Contains(t));
    }

    /// <summary>
    /// The value with <paramref name="remove"/> taken out and <paramref name="add"/>
    /// put in, every other token kept in order. Null when nothing is left (the
    /// registry value should be deleted). Windows writes "~ " first for layers set
    /// from the Properties dialog; we keep that format.
    /// </summary>
    public static string? Merge(string? current, IEnumerable<string> remove, IEnumerable<string> add)
    {
        var tokens = Tokens(current, out bool tilde);
        var drop = new HashSet<string>(remove, StringComparer.OrdinalIgnoreCase);
        tokens.RemoveAll(t => drop.Contains(t));
        foreach (var f in add)
            if (!tokens.Contains(f, StringComparer.OrdinalIgnoreCase)) tokens.Add(f);
        if (tokens.Count == 0) return null;
        // A value that only had other layers keeps its original form; ours always gets "~".
        bool needTilde = tilde || add.Any() || current == null;
        return (needTilde ? "~ " : "") + string.Join(' ', tokens);
    }
}

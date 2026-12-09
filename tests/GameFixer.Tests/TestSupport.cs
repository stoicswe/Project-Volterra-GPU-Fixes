using System.Text;
using GameFixer.Fixing;
using GameFixer.Platform;

namespace GameFixer.Tests;

/// <summary>Stand-in for Windows: every call is recorded, every failure can be switched on.</summary>
public sealed class FakeSystem : ISystem
{
    public string? SteamDir;
    public bool SteamRunning;
    public bool ShutdownWorks = true;
    public int ShutdownCalls, StartSteamCalls, StartWatcherCalls, StopWatcherCalls, RestorePointCalls;
    public Dictionary<string, string> Autostart = new();
    public bool AutostartThrows;
    public bool GpuReset;
    public bool GpuResetThrows;
    public bool RestorePointWorks = true;
    public bool Admin = true;

    public string? FindSteamDir() => SteamDir;
    public bool IsSteamRunning() => SteamRunning;

    public bool ShutdownSteam(string steamDir, TimeSpan timeout)
    {
        ShutdownCalls++;
        if (ShutdownWorks) SteamRunning = false;
        return ShutdownWorks;
    }

    public void StartSteam(string steamDir)
    {
        StartSteamCalls++;
        SteamRunning = true;
    }

    public string? GetAutostart(string name) => Autostart.GetValueOrDefault(name);

    public Dictionary<string, string> CompatLayers = new(StringComparer.OrdinalIgnoreCase);
    public bool CompatLayersThrows;
    public string? GetCompatLayers(string exePath) => CompatLayers.GetValueOrDefault(exePath);

    public void SetCompatLayers(string exePath, string? value)
    {
        if (CompatLayersThrows) throw new UnauthorizedAccessException("registry locked (test)");
        if (value == null) CompatLayers.Remove(exePath);
        else CompatLayers[exePath] = value;
    }

    public void SetAutostart(string name, string? command)
    {
        if (AutostartThrows) throw new UnauthorizedAccessException("registry locked (test)");
        if (command == null) Autostart.Remove(name);
        else Autostart[name] = command;
    }

    /// <summary>Fake proxy DLLs start with this text instead of a version resource.</summary>
    public const string WrapperSignature = "VOLTERRA-WRAPPER";

    public bool IsWrapperBinary(string path) =>
        File.Exists(path) && File.ReadAllText(path).StartsWith(WrapperSignature, StringComparison.Ordinal);

    public bool GpuResetSince(DateTime utc) =>
        GpuResetThrows ? throw new InvalidOperationException("event log unavailable (test)") : GpuReset;

    public DateTime? BootUtc;
    public DateTime? LastBootUtc => BootUtc;
    public List<SystemCrashEvent> SystemCrashes = new();
    public bool SystemCrashesThrow;
    public IReadOnlyList<SystemCrashEvent> SystemCrashesSince(DateTime utc) =>
        SystemCrashesThrow ? throw new InvalidOperationException("event log unavailable (test)")
                           : SystemCrashes.Where(e => e.TimeUtc >= utc).OrderBy(e => e.TimeUtc).ToList();

    public bool CreateRestorePoint(string description)
    {
        RestorePointCalls++;
        return RestorePointWorks;
    }

    public bool IsAdmin => Admin;
    public string? CurrentExe => "/opt/gamefixer/GameFixer.exe";
    public void StartWatcher() => StartWatcherCalls++;
    public void StopWatcher() => StopWatcherCalls++;
}

public sealed class FakeRegistry : IMachineRegistry
{
    public Dictionary<(string, string), int> Values = new();
    public string? FailOnSet;

    public int? GetDword(string key, string name) => Values.TryGetValue((key, name), out var v) ? v : null;

    public void SetDword(string key, string name, int value)
    {
        if (name == FailOnSet) throw new UnauthorizedAccessException($"access denied to {name} (test)");
        Values[(key, name)] = value;
    }

    public void DeleteValue(string key, string name) => Values.Remove((key, name));
    public HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase);
    public bool KeyExists(string key) => Keys.Contains(key) || Values.Keys.Any(k => string.Equals(k.Item1, key, StringComparison.OrdinalIgnoreCase));
    public void DeleteKey(string key)
    {
        Keys.Remove(key);
        foreach (var k in Values.Keys.Where(k => string.Equals(k.Item1, key, StringComparison.OrdinalIgnoreCase)).ToList()) Values.Remove(k);
    }
}

/// <summary>Collects AppLog lines for one test.</summary>
public sealed class LogCapture : IDisposable
{
    public List<(LogLevel Level, string Area, string Text)> Lines { get; } = new();

    public LogCapture() => AppLog.Written += OnWritten;
    private void OnWritten(LogLevel l, string a, string t) { lock (Lines) Lines.Add((l, a, t)); }
    public void Dispose() => AppLog.Written -= OnWritten;

    public bool Has(LogLevel level, string text) => Lines.Any(l => l.Level == level && l.Text.Contains(text, StringComparison.Ordinal));
    public bool Has(string text) => Lines.Any(l => l.Text.Contains(text, StringComparison.Ordinal));
    public string Dump() => string.Join("\n", Lines.Select(l => $"{l.Level} [{l.Area}] {l.Text}"));
}

/// <summary>
/// A throw-away PC in a temp folder: Game Fixer install (fake DLLs + the repo's
/// real profiles), a Steam install with libraries, games and accounts.
/// </summary>
public sealed class TestEnv : IDisposable
{
    public const int Peak = 3527290;
    public const string LocalConfigTemplate =
        "\"UserLocalConfigStore\"\n{\n\t\"Software\"\n\t{\n\t\t\"Valve\"\n\t\t{\n\t\t\t\"Steam\"\n\t\t\t{\n" +
        "\t\t\t\t\"apps\"\n\t\t\t\t{\n\t\t\t\t\t\"3527290\"\n\t\t\t\t\t{\n\t\t\t\t\t\t\"LastPlayed\"\t\t\"1733500000\"\n" +
        "\t\t\t\t\t}\n\t\t\t\t}\n\t\t\t}\n\t\t}\n\t}\n}\n";

    public string Root { get; }
    public AppLayout Layout { get; }
    public FakeSystem System { get; } = new();
    public string SteamDir => Path.Combine(Root, "steam");
    public string TempDir => Path.Combine(Root, "temp");
    public string UserProfile => Path.Combine(Root, "user");

    public TestEnv(bool withPayload = true, bool withProfiles = true)
    {
        Root = Path.Combine(Path.GetTempPath(), "gf-test-" + Guid.NewGuid().ToString("N")[..12]);
        Layout = new AppLayout(Path.Combine(Root, "install"), Path.Combine(Root, "data"), Path.Combine(Root, "system"));
        Directory.CreateDirectory(Layout.InstallDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(UserProfile);
        if (withPayload)
        {
            Directory.CreateDirectory(Layout.WrapperPayloadDir);
            foreach (var dll in GameInspector.ProxyDlls)
                File.WriteAllText(Path.Combine(Layout.WrapperPayloadDir, dll), FakeSystem.WrapperSignature + " " + dll);
        }
        if (withProfiles)
        {
            Directory.CreateDirectory(Layout.ProfilesDir);
            foreach (var f in Directory.GetFiles(RepoProfilesDir(), "*.json"))
                File.Copy(f, Path.Combine(Layout.ProfilesDir, Path.GetFileName(f)));
        }
        Directory.CreateDirectory(Path.Combine(SteamDir, "steamapps", "common"));
        System.SteamDir = SteamDir;
    }

    public static string RepoProfilesDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "profiles");
            if (File.Exists(Path.Combine(p, "peak.json"))) return p;
        }
        throw new DirectoryNotFoundException("repo profiles/ folder not found above " + AppContext.BaseDirectory);
    }

    public GameFixService Service() => new(Layout, System);
    public CrashDetector Detector() => new(Layout, System, TempDir, UserProfile);

    /// <summary>Minimal PE header with the given machine type.</summary>
    public static byte[] FakeExe(ushort machine)
    {
        var b = new byte[0x200];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(b, 0x80);
        BitConverter.GetBytes(machine).CopyTo(b, 0x84);
        return b;
    }

    /// <summary>Installs a game in a Steam library. Returns its install folder.</summary>
    public string AddGame(int appId, string name, string folder, bool unity = true, ushort machine = GameInspector.MachineX64,
                          string? library = null, string? antiCheat = null)
    {
        var lib = library ?? SteamDir;
        var apps = Path.Combine(lib, "steamapps");
        var dir = Path.Combine(apps, "common", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, folder + ".exe"), FakeExe(machine));
        if (unity)
        {
            Directory.CreateDirectory(Path.Combine(dir, folder + "_Data"));
            File.WriteAllText(Path.Combine(dir, folder + "_Data", "app.info"), $"Studio\n{name}\n");
            File.WriteAllText(Path.Combine(dir, "UnityPlayer.dll"), "unity");
            File.WriteAllBytes(Path.Combine(dir, "UnityCrashHandler64.exe"), FakeExe(GameInspector.MachineX64));
        }
        if (antiCheat != null) Directory.CreateDirectory(Path.Combine(dir, antiCheat));
        File.WriteAllText(Path.Combine(apps, $"appmanifest_{appId}.acf"),
            $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{appId}\"\n\t\"name\"\t\t\"{name}\"\n\t\"installdir\"\t\t\"{folder}\"\n}}\n");
        return dir;
    }

    public string AddPeak() => AddGame(Peak, "PEAK", "PEAK");

    public string ExeOf(string gameDir) => Path.Combine(gameDir, Path.GetFileName(gameDir) + ".exe");

    /// <summary>Adds a Steam account with a localconfig.vdf. Returns its path.</summary>
    public string AddAccount(string accountId = "12345", string? content = null)
    {
        var cfgDir = Path.Combine(SteamDir, "userdata", accountId, "config");
        Directory.CreateDirectory(cfgDir);
        var file = Path.Combine(cfgDir, "localconfig.vdf");
        File.WriteAllText(file, content ?? LocalConfigTemplate);
        return file;
    }

    public void AddLibrary(string path) =>
        File.WriteAllText(Path.Combine(SteamDir, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"" + SteamDir.Replace("\\", "\\\\") + "\"\n\t}\n" +
            "\t\"1\"\n\t{\n\t\t\"path\"\t\t\"" + path.Replace("\\", "\\\\") + "\"\n\t}\n}\n");

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

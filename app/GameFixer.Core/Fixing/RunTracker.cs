using System.Text.Json;
using GameFixer.Platform;

namespace GameFixer.Fixing;

/// <summary>A game run the watcher saw start. <paramref name="Level"/> is the fix level it started with.</summary>
public sealed record TrackedRun(int AppId, int Pid, DateTime StartUtc, int Level);

/// <summary>
/// Remembers which games are running in running.json, so a run survives the
/// watcher itself going away. If the whole PC goes down (a graphics driver
/// bugcheck, a hard freeze), the watcher never sees the game end; at the next
/// login the entry is still here and <see cref="CrashDetector.EvaluateInterrupted"/>
/// decides what happened. Every failure here is logged and ignored: losing this
/// file only loses that one signal.
/// </summary>
public sealed class RunTracker
{
    private readonly string _file;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public RunTracker(AppLayout layout) => _file = layout.RunningFile;

    public IReadOnlyList<TrackedRun> Load()
    {
        try
        {
            if (File.Exists(_file))
                return JsonSerializer.Deserialize<List<TrackedRun>>(File.ReadAllText(_file), Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Warn("runs", $"{_file} unreadable; starting with no running games", ex);
        }
        return new List<TrackedRun>();
    }

    public void Started(TrackedRun run) =>
        Save(Load().Where(r => r.Pid != run.Pid).Append(run).ToList());

    public void Ended(int pid) => Save(Load().Where(r => r.Pid != pid).ToList());

    private void Save(List<TrackedRun> runs)
    {
        try { AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(runs, Options)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("runs", $"could not write {_file}", ex);
        }
    }
}

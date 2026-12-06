using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

public class ChangeJournalTests
{
    [Fact]
    public void SurvivesARestart()
    {
        using var env = new TestEnv();
        var file = Path.Combine(env.Root, "j.json");
        var j = new ChangeJournal(file, env.System);
        j.Add(new Change { Kind = "FileAdded", Path = "/x/d3d12.dll", AppId = 5 });
        j.Add(new Change { Kind = "RunKey", ValueName = "GameFixerWatcher" });

        var again = new ChangeJournal(file, env.System);
        Assert.False(again.WasDamaged);
        Assert.Equal(2, again.Changes.Count);
        Assert.True(again.HasFile("/X/D3D12.DLL"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"Kind\": \"FileAdded\"}")]   // object instead of list
    public void DamagedJournalIsKeptAndReported(string content)
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        var file = Path.Combine(env.Root, "j.json");
        File.WriteAllText(file, content);

        var j = new ChangeJournal(file, env.System);
        Assert.True(j.WasDamaged);
        Assert.Empty(j.Changes);
        Assert.Equal(content, File.ReadAllText(file + ".broken"));
        Assert.True(log.Has(LogLevel.Error, "can't be undone automatically"), log.Dump());
    }

    [Fact]
    public void UndoRunsNewestFirstAndKeepsFailuresForRetry()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry();
        reg.Values[("K", "A")] = 99;
        reg.Values[("K", "B")] = 99;
        var file = Path.Combine(env.Root, "j.json");
        var j = new ChangeJournal(file, env.System, reg);
        j.Add(new Change { Kind = "RegistryValue", RegistryKey = "K", ValueName = "A", OldDword = 2 });
        j.Add(new Change { Kind = "RegistryValue", RegistryKey = "K", ValueName = "B", OldDword = null });
        reg.FailOnSet = "A";

        var failed = j.Undo(_ => true);
        Assert.Single(failed);
        Assert.Equal("A", failed[0].Change.ValueName);
        Assert.False(reg.Values.ContainsKey(("K", "B")), "B had no old value, so it is deleted");
        Assert.Single(new ChangeJournal(file, env.System, reg).Changes);

        reg.FailOnSet = null;
        Assert.Empty(j.Undo(_ => true));
        Assert.Equal(2, reg.Values[("K", "A")]);
        Assert.Empty(new ChangeJournal(file, env.System, reg).Changes);
    }

    [Fact]
    public void RegistryChangeWithoutRegistryFailsCleanly()
    {
        using var env = new TestEnv();
        var j = new ChangeJournal(Path.Combine(env.Root, "j.json"), env.System);
        j.Add(new Change { Kind = "RegistryValue", RegistryKey = "K", ValueName = "A", OldDword = 1 });
        var failed = j.Undo(_ => true);
        Assert.IsType<InvalidOperationException>(Assert.Single(failed).Error);
    }

    [Fact]
    public void UnknownKindFailsCleanly()
    {
        using var env = new TestEnv();
        var j = new ChangeJournal(Path.Combine(env.Root, "j.json"), env.System);
        j.Add(new Change { Kind = "SomethingFromTheFuture" });
        var failed = j.Undo(_ => true);
        Assert.Contains("unknown change kind", Assert.Single(failed).Error.Message);
    }

    [Fact]
    public void FileReplacedByAGameUpdateIsLeftAlone()
    {
        using var env = new TestEnv();
        var path = Path.Combine(env.Root, "d3d12.dll");
        File.WriteAllText(path, "the game's own dll after an update");
        var j = new ChangeJournal(Path.Combine(env.Root, "j.json"), env.System);
        j.Add(new Change { Kind = "FileAdded", Path = path });

        Assert.Empty(j.Undo(_ => true));
        Assert.True(File.Exists(path));
        Assert.Empty(j.Changes);
    }

    [Fact]
    public void AlreadyDeletedFileIsFine()
    {
        using var env = new TestEnv();
        var j = new ChangeJournal(Path.Combine(env.Root, "j.json"), env.System);
        j.Add(new Change { Kind = "FileAdded", Path = Path.Combine(env.Root, "gone.dll") });
        Assert.Empty(j.Undo(_ => true));
    }

    [Fact]
    public void AutostartFailureIsKept()
    {
        using var env = new TestEnv();
        env.System.Autostart["GameFixerWatcher"] = "x";
        env.System.AutostartThrows = true;
        var j = new ChangeJournal(Path.Combine(env.Root, "j.json"), env.System);
        j.Add(new Change { Kind = "RunKey", ValueName = "GameFixerWatcher" });
        Assert.Single(j.Undo(_ => true));
        Assert.Single(j.Changes);
    }
}

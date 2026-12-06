using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

public class SystemTweaksTests
{
    private const string K = SystemTweaks.KeyPath;

    [Fact]
    public void ApplySetsValuesAndUndoRestoresOriginals()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry();
        reg.Values[(K, "TdrDelay")] = 3;   // the player had a custom value
        var t = new SystemTweaks(env.Layout, env.System, reg);
        Assert.False(t.IsApplied());

        Assert.True(t.Apply().Ok);
        Assert.True(t.IsApplied());
        Assert.Equal(8, reg.Values[(K, "TdrDelay")]);
        Assert.Equal(15, reg.Values[(K, "TdrDdiDelay")]);
        Assert.Equal(1, env.System.RestorePointCalls);

        Assert.True(t.Undo().Ok);
        Assert.Equal(3, reg.Values[(K, "TdrDelay")]);
        Assert.False(reg.Values.ContainsKey((K, "TdrDdiDelay")));
    }

    [Fact]
    public void ApplyingTwiceKeepsTheTrueOriginal()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry();
        var t = new SystemTweaks(env.Layout, env.System, reg);
        t.Apply();
        t.Apply();
        Assert.Equal(2, new ChangeJournal(env.Layout.SystemJournalFile, env.System, reg).Changes.Count);
        t.Undo();
        Assert.Empty(reg.Values);
    }

    [Fact]
    public void WithoutAdminNothingChanges()
    {
        using var env = new TestEnv();
        env.System.Admin = false;
        var reg = new FakeRegistry();
        var t = new SystemTweaks(env.Layout, env.System, reg);
        var o = t.Apply();
        Assert.True(o.Has(Problem.NotAdmin));
        Assert.Contains("Say Yes", o.UserSummary);
        Assert.Empty(reg.Values);
        Assert.True(t.Undo().Has(Problem.NotAdmin));
    }

    [Fact]
    public void NoRestorePointStillApplies()
    {
        using var env = new TestEnv();
        using var log = new LogCapture();
        env.System.RestorePointWorks = false;
        var reg = new FakeRegistry();
        Assert.True(new SystemTweaks(env.Layout, env.System, reg).Apply().Ok);
        Assert.True(log.Has(LogLevel.Warn, "no restore point"), log.Dump());
    }

    [Fact]
    public void RegistryRefusalIsReportedPerValue()
    {
        using var env = new TestEnv();
        var reg = new FakeRegistry { FailOnSet = "TdrDdiDelay" };
        var o = new SystemTweaks(env.Layout, env.System, reg).Apply();
        Assert.False(o.Ok);
        Assert.True(o.Has(Problem.RegistryError));
        Assert.Contains("TdrDdiDelay", o.Issues[0].Detail);
        Assert.Contains("access denied", o.Issues[0].Detail);
        Assert.Equal(8, reg.Values[(K, "TdrDelay")]);   // the other value still went in
    }

    [Fact]
    public void DamagedSystemJournalIsReportedOnUndo()
    {
        using var env = new TestEnv();
        File.WriteAllText(env.Layout.SystemJournalFile, "nope");
        var o = new SystemTweaks(env.Layout, env.System, new FakeRegistry()).Undo();
        Assert.True(o.Has(Problem.UndoIncomplete));
    }
}

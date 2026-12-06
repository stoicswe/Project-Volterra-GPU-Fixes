using GameFixer.Fixing;
using GameFixer.Platform;
using Xunit;

namespace GameFixer.Tests;

public class OutcomeTests
{
    [Fact]
    public void NotesKeepOutcomeOkFailuresDoNot()
    {
        var o = new Outcome().Add(Problem.AntiCheat, "PEAK", "EAC folder");
        Assert.True(o.Ok);
        o.Add(Problem.DiskError, "PEAK", "disk full");
        Assert.False(o.Ok);
    }

    [Fact]
    public void SameProblemSameGameIsReportedOnce()
    {
        var o = new Outcome().Add(Problem.FilesInUse, "PEAK", "a").Add(Problem.FilesInUse, "PEAK", "b")
                             .Add(Problem.FilesInUse, "Other", "c");
        Assert.Equal(2, o.Issues.Count);
    }

    [Fact]
    public void FailuresAreLoggedWithTheExceptionDetail()
    {
        using var log = new LogCapture();
        var o = new Outcome().Add(Problem.NoPermission, "PEAK", "copying d3d12.dll", new UnauthorizedAccessException("denied by test"));
        Assert.Contains("denied by test", o.Issues[0].Detail);
        Assert.True(log.Has(LogLevel.Warn, "NoPermission (PEAK)"), log.Dump());
    }

    [Fact]
    public void EveryProblemHasPlainWords()
    {
        foreach (var p in Enum.GetValues<Problem>())
        {
            var text = UserText.For(p, "PEAK");
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("Something went wrong", text);
            Assert.DoesNotContain("0x", text);
            Assert.DoesNotContain("Exception", text);
        }
    }

    [Theory]
    [InlineData(32, Problem.FilesInUse)]
    [InlineData(33, Problem.FilesInUse)]
    [InlineData(112, Problem.DiskError)]
    public void FileErrorsMapToSomethingThePlayerCanDo(int win32, Problem expected)
    {
        var ex = new IOException("test") { HResult = unchecked((int)0x80070000) | win32 };
        Assert.Equal(expected, UserText.ForFileError(ex));
    }

    [Fact]
    public void AccessDeniedMapsToNoPermission() =>
        Assert.Equal(Problem.NoPermission, UserText.ForFileError(new UnauthorizedAccessException()));

    [Fact]
    public void MergeKeepsAllIssues()
    {
        var a = new Outcome().Add(Problem.DiskError, "A", "x");
        var b = new Outcome().Add(Problem.SteamWouldNotClose, "", "y");
        a.Merge(b);
        Assert.True(a.Has(Problem.DiskError) && a.Has(Problem.SteamWouldNotClose));
        Assert.Contains("\n\n", a.UserSummary);
    }
}

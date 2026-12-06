using GameFixer.Fixing;
using GameFixer.Steam;
using Xunit;

public class VdfTests
{
    private const string LocalConfig =
        "\"UserLocalConfigStore\"\n{\n\t\"Software\"\n\t{\n\t\t\"Valve\"\n\t\t{\n\t\t\t\"Steam\"\n\t\t\t{\n" +
        "\t\t\t\t\"apps\"\n\t\t\t\t{\n\t\t\t\t\t\"3527290\"\n\t\t\t\t\t{\n\t\t\t\t\t\t\"LastPlayed\"\t\t\"1733500000\"\n" +
        "\t\t\t\t\t}\n\t\t\t\t}\n\t\t\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t\t\t}\n\t\t}\n\t}\n}\n";

    [Fact]
    public void RoundTripsSteamFormatExactly()
    {
        Assert.Equal(LocalConfig, Vdf.Serialize(Vdf.Parse(LocalConfig)));
    }

    [Fact]
    public void ParsesEscapedPaths()
    {
        var root = Vdf.Parse(LocalConfig);
        Assert.Equal(@"C:\Program Files (x86)\Steam", root.Path("UserLocalConfigStore", "Software", "Valve", "Steam")!.GetString("path"));
    }

    [Fact]
    public void SetAndUndoLaunchOptions()
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, LocalConfig);
        Assert.Null(LaunchOptions.Get(file, 3527290));
        LaunchOptions.Set(file, 3527290, "-force-d3d11 -gpuCulling false");
        Assert.Equal("-force-d3d11 -gpuCulling false", LaunchOptions.Get(file, 3527290));
        LaunchOptions.Set(file, 3527290, null);
        Assert.Equal(LocalConfig, File.ReadAllText(file));
        File.Delete(file);
        File.Delete(file + ".gamefixer-backup");
    }

    [Fact]
    public void RefusesUnrecognisedFormat()
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, "\"UserLocalConfigStore\" { \"Software\" { } }");  // not Steam's layout
        Assert.Throws<InvalidDataException>(() => LaunchOptions.Set(file, 1, "-x"));
        File.Delete(file);
    }

    [Theory]
    [InlineData("-force-d3d11 -gpuCulling false", null, "-force-d3d11 -gpuCulling false")]
    [InlineData("-force-d3d11 -gpuCulling false", "-windowed", "-force-d3d11 -gpuCulling false -windowed")]
    [InlineData("-force-d3d11", "-force-d3d11 -windowed", "-force-d3d11 -windowed")]
    [InlineData("-force-d3d11", "MANGOHUD=1 %command% -windowed", "MANGOHUD=1 %command% -windowed -force-d3d11")]
    public void CombinesWithUserOptions(string ours, string? existing, string expected)
    {
        Assert.Equal(expected, LaunchOptions.Combine(ours, existing));
    }
}

public class VdfEdgeCaseTests
{
    [Fact]
    public void UnterminatedStringIsAnError() =>
        Assert.Throws<FormatException>(() => Vdf.Parse("\"a\" { \"b\" \"c"));

    [Fact]
    public void MissingClosingBraceIsAnError() =>
        Assert.Throws<FormatException>(() => Vdf.Parse("\"a\" { \"b\" \"c\""));

    [Fact]
    public void StrayClosingBraceIsAnError() =>
        Assert.Throws<FormatException>(() => Vdf.Parse("\"a\" \"b\" }"));

    [Fact]
    public void KeyWithoutValueIsAnError() =>
        Assert.Throws<FormatException>(() => Vdf.Parse("\"a\""));

    [Fact]
    public void CommentsAndConditionalsAreSkipped()
    {
        var root = Vdf.Parse("// header\n\"a\"\n{\n\t\"b\"\t\"1\" [$WIN32]\n\t// note\n\t\"c\"\t\"2\"\n}\n");
        Assert.Equal("1", root.GetObject("a")!.GetString("b"));
        Assert.Equal("2", root.GetObject("a")!.GetString("c"));
    }

    [Fact]
    public void LookupsIgnoreCaseAndKeepOrder()
    {
        var root = Vdf.Parse("\"Apps\" { \"2\" \"x\" \"1\" \"y\" }");
        var apps = root.GetObject("apps")!;
        Assert.Equal(new[] { "2", "1" }, apps.Entries.Select(e => e.Key));
        apps.SetString("NEW", "z");
        Assert.Equal("z", apps.GetString("new"));
        Assert.True(apps.Remove("2"));
        Assert.False(apps.Remove("missing"));
    }

    [Fact]
    public void BareWordsAreAccepted()
    {
        var root = Vdf.Parse("a { b c }");
        Assert.Equal("c", root.GetObject("a")!.GetString("b"));
    }
}

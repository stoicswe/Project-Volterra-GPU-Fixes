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

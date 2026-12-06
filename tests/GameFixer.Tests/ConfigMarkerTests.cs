using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

public class ConfigMarkerTests
{
    // GameInspector.IsOurFile looks for this exact text in gpuwrap.json.
    [Fact]
    public void IndentedJsonKeepsMarkerSpacing()
    {
        var o = new JsonObject { ["writtenBy"] = "Game Fixer", ["level"] = 2 };
        var text = o.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        Assert.Contains("\"writtenBy\": \"Game Fixer\"", text);
        Assert.Contains("\"level\": 2", text);  // the wrapper's flat reader expects "key": value
    }
}

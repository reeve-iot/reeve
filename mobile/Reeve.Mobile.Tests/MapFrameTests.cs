using System.Text.Json;
using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;
using Xunit;

namespace Reeve.Mobile.Tests;

public sealed class MapFrameTests
{
    private static readonly MapFrame Frame = new(
        HomeLatitude: 55.0900,
        HomeLongitude: 18.0700,
        HomeRadiusMetres: 150.0,
        People:
        [
            new MapFramePerson("d1", "u1", "A", "Alex", "Pixel 8", 55.1111111, 18.111111, true),
            new MapFramePerson("d2", "u2", "A", "Ala", null, 55.1200, 18.1700, false),
        ]);

    [Fact]
    public void Serialises_with_camelCase_keys_the_page_script_reads()
    {
        var json = MapFrame.Serialise(Frame);

        json.Should().Contain("\"homeLatitude\":55.09");
        json.Should().Contain("\"people\":[");
        json.Should().Contain("\"isHome\":true");
    }

    [Fact]
    public void Base64_round_trips_through_the_bridge_encoding()
    {
        MapFrame.Serialise(Frame).Should().NotContain("\n").And.NotContain("\r");

        var encoded = MapFrame.EncodeForBridge(Frame);

        encoded.Should().MatchRegex("^[A-Za-z0-9+/]*={0,2}$",
            "the bridge alphabet must contain no quote, backslash or newline that EvaluateJavaScriptAsync could mangle");

        var decoded = JsonSerializer.Deserialize<JsonElement>(
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
        decoded.GetProperty("people").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void Survives_a_display_name_containing_quotes_and_a_newline()
    {
        var awkward = new MapFrame(0, 0, 100, [new MapFramePerson("d1", "u1", "O", "O'Brien \"Bob\"\n<script>", null, 1, 2, false)]);

        var encoded = MapFrame.EncodeForBridge(awkward);
        encoded.Should().MatchRegex("^[A-Za-z0-9+/]*={0,2}$");

        var decoded = JsonSerializer.Deserialize<JsonElement>(
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
        decoded.GetProperty("people")[0].GetProperty("name").GetString()
            .Should().Be("O'Brien \"Bob\"\n<script>");
    }
}

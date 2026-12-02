using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PoolJsonValuesTests
{
    [Fact]
    public void Primitives_become_clr_values()
    {
        using var document = JsonDocument.Parse("[\"text\",true,false,3,1.5,null]");
        var values = document.RootElement.EnumerateArray().Select(PoolJsonValues.ToClr).ToArray();

        values.Should().Equal("text", true, false, 3L, 1.5, null);
        values[3].Should().BeOfType<long>();
        values[4].Should().BeOfType<double>();
    }

    [Fact]
    public void Objects_and_arrays_stay_json()
    {
        using var document = JsonDocument.Parse("{\"object\":{\"a\":1},\"array\":[1,2]}");

        var values = PoolJsonValues.ToClr(document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value));

        values!["object"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
        values["array"].Should().BeOfType<JsonElement>().Which.GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void A_missing_dictionary_stays_missing()
    {
        PoolJsonValues.ToClr((IReadOnlyDictionary<string, JsonElement>?)null).Should().BeNull();
    }
}

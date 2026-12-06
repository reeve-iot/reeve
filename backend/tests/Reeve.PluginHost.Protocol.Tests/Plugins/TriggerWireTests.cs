using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class TriggerWireTests
{
    private const string Value = "recognisable-trigger-value-7c2e";

    private static JsonElement Text(string text) => JsonDocument.Parse(JsonSerializer.Serialize(text)).RootElement.Clone();

    [Fact]
    public void No_trigger_record_prints_a_configuration_value_or_a_payload_value()
    {
        var records = new object[]
        {
            new TriggerArmRequest("reeve.demo.trigger", Guid.NewGuid(), new Dictionary<string, string> { ["Token"] = Value }),
            new TriggerFireRequest(Guid.NewGuid(), Value, new Dictionary<string, JsonElement> { ["Zone"] = Text(Value) }),
        };

        foreach (var record in records)
        {
            record.ToString().Should().NotContain(Value);
        }
    }

    [Fact]
    public void A_trigger_record_prints_the_names_it_carries()
    {
        var owner = Guid.NewGuid();

        new TriggerArmRequest("reeve.demo.trigger", owner, new Dictionary<string, string> { ["Token"] = Value }).ToString()
            .Should().Contain("reeve.demo.trigger").And.Contain("Token").And.Contain(owner.ToString());
        new TriggerFireRequest(Guid.NewGuid(), "key", new Dictionary<string, JsonElement> { ["Zone"] = Text(Value) }).ToString()
            .Should().Contain("Zone");
    }
}

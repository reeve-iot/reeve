using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class BlockWireTests
{
    private const string Value = "recognisable-block-value-1f3a";

    private static JsonElement Text(string text) => JsonElement.Parse(JsonSerializer.Serialize(text));

    [Fact]
    public void No_block_record_prints_a_value()
    {
        var handle = Guid.NewGuid();
        var records = new object[]
        {
            new BlockExecuteRequest("reeve.demo.block", new Dictionary<string, JsonElement> { ["Input"] = Text(Value) }, "node", Guid.NewGuid(), Guid.NewGuid(), ["Out"], handle, new Dictionary<string, string> { ["Input"] = "List<Device>?" }, DateTimeOffset.UnixEpoch),
            new BlockExecuteResponse(new Dictionary<string, JsonElement> { ["Output"] = Text(Value) }),
            new BlockSecretRevealRequest(Guid.NewGuid(), handle, "Headers"),
            new BlockSecretRevealResponse(new Dictionary<string, string> { ["Key"] = Value }),
        };

        foreach (var record in records)
        {
            var text = record.ToString()!;
            text.Should().NotContain(Value);
            text.Should().NotContain(handle.ToString());
        }
    }

    [Fact]
    public void A_block_record_prints_the_names_it_carries()
    {
        var request = new BlockExecuteRequest("reeve.demo.block", new Dictionary<string, JsonElement> { ["Input"] = Text(Value) }, "node", Guid.NewGuid(), Guid.NewGuid(), ["Out"], null, new Dictionary<string, string> { ["Input"] = "Room" }, DateTimeOffset.UnixEpoch);

        request.ToString().Should().Contain("Input").And.Contain("reeve.demo.block");
        new BlockExecuteResponse(new Dictionary<string, JsonElement> { ["Output"] = Text(Value) }).ToString().Should().Contain("Output");
        new BlockSecretRevealResponse(new Dictionary<string, string> { ["Key"] = Value }).ToString().Should().Contain("Key");
    }
}

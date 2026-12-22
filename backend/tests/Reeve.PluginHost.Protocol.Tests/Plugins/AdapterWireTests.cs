using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class AdapterWireTests
{
    [Fact]
    public void No_adapter_request_prints_a_message_or_a_payload()
    {
        var holders = new[] { typeof(AdapterMessageRequest), typeof(AdapterDataFrameRequest) };

        var printed = AdapterWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();

        printed.Should().HaveCountGreaterThanOrEqualTo(holders.Length);
        printed.Should().OnlyContain(text => !text.Contains(AdapterWireSamples.Marker, StringComparison.Ordinal) && !text.Contains("dev-1", StringComparison.Ordinal) && !text.Contains("temperature", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("DataKind = vendor.frame", StringComparison.Ordinal) && text.Contains("PayloadLength = ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_message_crosses_as_the_exact_json_it_was_written_from()
    {
        var (value, info) = AdapterWireSamples.Entries()["AdapterMessageRequest/populated"];

        var back = (AdapterMessageRequest)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

        back.Message.GetRawText().Should().Be(((AdapterMessageRequest)value).Message.GetRawText());
    }
}

using AwesomeAssertions;
using MQTTnet;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests;

public class MqttTraceContextTests
{
    private static readonly DeviceStateMessage State = new("dev-1", new Dictionary<string, object> { ["on"] = true });

    [Fact]
    public void Trace_context_written_with_the_payload_is_read_back_with_it()
    {
        const string traceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        const string traceState = "reeve=zażółć,vendor=1";

        var message = new MqttApplicationMessageBuilder()
            .WithTopic("t")
            .WithAdapterPayload(State, traceParent, traceState)
            .Build();
        var envelope = message.ToAdapterEnvelope<DeviceStateMessage>();

        envelope!.TraceParent.Should().Be(traceParent);
        envelope.TraceState.Should().Be(traceState);
        envelope.Payload.ExternalId.Should().Be("dev-1");
    }

    [Fact]
    public void A_message_without_trace_context_reads_back_without_it()
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic("t")
            .WithAdapterPayload(State)
            .Build();
        var envelope = message.ToAdapterEnvelope<DeviceStateMessage>();

        message.UserProperties.Should().BeNullOrEmpty();
        envelope!.TraceParent.Should().BeNull();
        envelope.TraceState.Should().BeNull();
    }
}

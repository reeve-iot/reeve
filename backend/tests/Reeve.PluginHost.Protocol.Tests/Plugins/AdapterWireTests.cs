using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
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

    [Fact]
    public void No_observation_or_checkpoint_record_prints_a_payload_or_a_checkpoint()
    {
        var holders = new[] { typeof(ObserveRequest), typeof(ObservationWire), typeof(CheckpointWire), typeof(CheckpointAnswer), typeof(CheckpointRestoreRequest) };
        var entries = AdapterWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();
        var wire = new ObservationWire(new WorkloadInstanceRef(Guid.NewGuid(), "wl-1"), Guid.NewGuid(), 1, "vendor.frame", "{\"key\":\"" + AdapterWireSamples.Marker + "\"}", "msg-7", DateTimeOffset.UnixEpoch);
        var printed = entries.Append(wire.ToString()).Append(new CheckpointWire("{\"state\":\"" + AdapterWireSamples.Marker + "\"}", true).ToString()).ToList();

        entries.Should().HaveCountGreaterThanOrEqualTo(holders.Length - 1);
        printed.Should().OnlyContain(text => !text.Contains(AdapterWireSamples.Marker, StringComparison.Ordinal) && !text.Contains("\"key\"", StringComparison.Ordinal) && !text.Contains("\"state\"", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("FrameKind = vendor.frame", StringComparison.Ordinal) && text.Contains("PayloadLength = ", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("JsonLength = ", StringComparison.Ordinal) && text.Contains("Complete = True", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("CheckpointLength = ", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_gap_reason_of_the_sdk_has_a_mirror()
    {
        var reasons = Enum.GetValues<ObservationGapReason>();

        reasons.Select(reason => AdapterObservationWireMapping.ToSdk(AdapterObservationWireMapping.ToWire(reason))).Should().Equal(reasons);
        Enum.GetNames<ObservationGapReasonWire>().Should().BeEquivalentTo(Enum.GetNames<ObservationGapReason>());
    }

    [Fact]
    public void An_observation_and_a_checkpoint_survive_the_mapping_to_the_wire_and_back_member_by_member()
    {
        var observation = new AdapterObservation(new WorkloadInstanceRef(Guid.NewGuid(), "wl-1"), Guid.NewGuid(), 42, "vendor.frame", "{ \"a\" :  1 }", "msg-7", new DateTimeOffset(2026, 3, 4, 5, 6, 7, 123, TimeSpan.Zero));
        var checkpoint = new AdapterObservationCheckpoint("{ \"state\" : 1 }", true);

        AdapterObservationWireMapping.ToSdk(AdapterObservationWireMapping.ToWire(observation)).Should().Be(observation);
        AdapterObservationWireMapping.ToSdk(AdapterObservationWireMapping.ToWire(checkpoint)).Should().Be(checkpoint);
    }

    [Fact]
    public void An_observation_crosses_with_the_exact_payload_text_and_every_member()
    {
        var (value, info) = AdapterWireSamples.Entries()["ObserveRequest/populated"];

        var back = (ObserveRequest)JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!;

        back.Should().Be((ObserveRequest)value);
    }
}

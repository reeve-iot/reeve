using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationFrameClassifierTests
{
    private const string PluginKind = "matterClusterEvent";
    private const ObservedTelemetry All = ObservedTelemetry.State | ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot;

    private static readonly JsonElement Payload = JsonDocument.Parse("{}").RootElement;

    private static ObservationOptIn OptIn(ObservedTelemetry telemetry, params string[] kinds) =>
        ObservationOptIn.From(kinds.ToHashSet(), telemetry, "acme/adapter", "1.0.0");

    private static SessionEnvelope Frame(SessionFrameType type, string? dataKind = null) =>
        new("m1", type, Payload, dataKind);

    public static TheoryData<SessionFrameType, string?, ObservedTelemetry, string?> Rows => new()
    {
        { SessionFrameType.Snapshot, null, ObservedTelemetry.Snapshot, ObservationOptIn.SnapshotKind },
        { SessionFrameType.Snapshot, null, ObservedTelemetry.State | ObservedTelemetry.Discovered, null },
        { SessionFrameType.Data, SessionDataKinds.State, ObservedTelemetry.State, SessionDataKinds.State },
        { SessionFrameType.Data, SessionDataKinds.State, ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot, null },
        { SessionFrameType.Data, SessionDataKinds.Discovered, ObservedTelemetry.Discovered, SessionDataKinds.Discovered },
        { SessionFrameType.Data, SessionDataKinds.Discovered, ObservedTelemetry.State | ObservedTelemetry.Snapshot, null },
        { SessionFrameType.Data, SessionDataKinds.Health, All, null },
        { SessionFrameType.Data, null, All, null },
        { SessionFrameType.Data, "", All, null },
        { SessionFrameType.Data, PluginKind, ObservedTelemetry.None, PluginKind },
        { SessionFrameType.Data, "matterThreadStatus", All, null },
        { SessionFrameType.CommandResponse, null, All, null },
        { SessionFrameType.CommandResponse, PluginKind, All, null },
        { SessionFrameType.Heartbeat, null, All, null },
        { SessionFrameType.Ack, null, All, null },
        { SessionFrameType.Hello, null, All, null },
        { SessionFrameType.Close, null, All, null },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Classifies_each_frame_by_the_opt_in(SessionFrameType type, string? dataKind, ObservedTelemetry telemetry,
        string? expected)
    {
        ObservationFrameClassifier.KindOf(Frame(type, dataKind), OptIn(telemetry, PluginKind)).Should().Be(expected);
    }

    [Theory]
    [InlineData(SessionFrameType.Snapshot, null)]
    [InlineData(SessionFrameType.Data, SessionDataKinds.State)]
    [InlineData(SessionFrameType.Data, SessionDataKinds.Discovered)]
    [InlineData(SessionFrameType.Data, PluginKind)]
    public void Nothing_is_replicated_when_off(SessionFrameType type, string? dataKind)
    {
        ObservationFrameClassifier.KindOf(Frame(type, dataKind), ObservationOptIn.Off).Should().BeNull();
    }

    [Fact]
    public void A_plugin_kind_is_matched_exactly()
    {
        ObservationFrameClassifier.KindOf(Frame(SessionFrameType.Data, "MatterClusterEvent"), OptIn(All, PluginKind))
            .Should().BeNull();
    }
}

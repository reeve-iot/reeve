using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;
using Reeve.PluginObservation;

namespace Reeve.PluginDev.Tests;

public sealed class ObservedFrameRuleTests
{
    private static readonly IReadOnlySet<string> Declared = ObservedFrameRule.DataKindsOf(["sensorReading", "", "  "]);

    [Fact]
    public void A_data_kind_the_plugin_declared_replicates_as_itself()
    {
        ObservedFrameRule.KindOf(SessionFrameType.Data, "sensorReading", Declared, ObservedTelemetry.None)
            .Should().Be("sensorReading");
    }

    [Theory]
    [InlineData("sensorReadng")]
    [InlineData("")]
    [InlineData(null)]
    public void A_data_kind_the_plugin_did_not_declare_never_replicates(string? kind)
    {
        ObservedFrameRule.KindOf(SessionFrameType.Data, kind, Declared, ObservedTelemetry.State | ObservedTelemetry.Discovered)
            .Should().BeNull();
    }

    [Theory]
    [InlineData(SessionDataKinds.State, ObservedTelemetry.State, true)]
    [InlineData(SessionDataKinds.State, ObservedTelemetry.Discovered, false)]
    [InlineData(SessionDataKinds.Discovered, ObservedTelemetry.Discovered, true)]
    [InlineData(SessionDataKinds.Discovered, ObservedTelemetry.State, false)]
    public void Telemetry_kinds_replicate_only_when_the_plugin_opted_into_that_telemetry(string kind,
        ObservedTelemetry telemetry, bool replicates)
    {
        ObservedFrameRule.KindOf(SessionFrameType.Data, kind, Declared, telemetry)
            .Should().Be(replicates ? kind : null);
    }

    [Theory]
    [InlineData(SessionDataKinds.State)]
    [InlineData(SessionDataKinds.Discovered)]
    [InlineData(SessionDataKinds.Health)]
    [InlineData(ObservedFrameRule.SnapshotKind)]
    public void A_reserved_kind_declared_as_a_data_kind_does_not_replicate_as_one(string reserved)
    {
        var declared = ObservedFrameRule.DataKindsOf([reserved, "sensorReading"]);

        declared.Should().BeEquivalentTo(["sensorReading"]);
        ObservedFrameRule.KindOf(SessionFrameType.Data, reserved, declared, ObservedTelemetry.None).Should().BeNull();
    }

    [Fact]
    public void Health_never_replicates_even_when_every_telemetry_is_declared()
    {
        ObservedFrameRule.KindOf(SessionFrameType.Data, SessionDataKinds.Health, Declared,
            ObservedTelemetry.State | ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot).Should().BeNull();
    }

    [Theory]
    [InlineData(ObservedTelemetry.Snapshot, true)]
    [InlineData(ObservedTelemetry.State, false)]
    public void A_snapshot_frame_replicates_only_when_the_plugin_opted_into_snapshots(ObservedTelemetry telemetry,
        bool replicates)
    {
        ObservedFrameRule.KindOf(SessionFrameType.Snapshot, null, Declared, telemetry)
            .Should().Be(replicates ? ObservedFrameRule.SnapshotKind : null);
    }
}

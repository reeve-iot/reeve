using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReplicationEnabledTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    public void Session_writers_announce_when_peers_may_read(bool? replicated, bool? clustered, bool expected)
    {
        var mode = Resolve(replicated, clustered);

        mode.AnnouncesSessions.Should().Be(expected,
            "session markers let clustered readers distinguish an immediate gap from a missing session");
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void Explicit_observation_setting_wins(bool replicated, bool clustered, bool expected)
    {
        var mode = Resolve(replicated, clustered);
        mode.Enabled.Should().Be(expected);
        mode.Source.Should().Be(ObservationReplicationSettingSource.Explicit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unset_observation_setting_follows_explicit_coordination(bool clustered)
    {
        var mode = Resolve(null, clustered);
        mode.Enabled.Should().Be(clustered);
        mode.Source.Should().Be(ObservationReplicationSettingSource.Coordination);
    }

    [Fact]
    public void Unset_observation_and_coordination_settings_leave_replication_off()
    {
        var mode = Resolve(null, null);
        mode.Enabled.Should().BeFalse();
        mode.Source.Should().Be(ObservationReplicationSettingSource.Default);
    }

    private static ObservationReplicationMode Resolve(bool? replicated, bool? clustered)
    {
        var coordination = Options.Create(new CoordinationOptions { Clustered = clustered });
        var ownership = new OwnershipCoordinationMode(coordination);
        return new ObservationReplicationMode(Options.Create(new WorkloadObservationReplicationOptions { Enabled = replicated }),
            coordination, ownership);
    }
}

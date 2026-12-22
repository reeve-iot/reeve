using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReplicationEnabledTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explicit_observation_setting_wins(bool replicated)
    {
        var mode = Resolve(replicated);

        mode.Enabled.Should().Be(replicated);
        mode.Source.Should().Be(ObservationReplicationSettingSource.Explicit);
    }

    [Fact]
    public void Unset_observation_setting_leaves_replication_on()
    {
        var mode = Resolve(null);

        mode.Enabled.Should().BeTrue();
        mode.Source.Should().Be(ObservationReplicationSettingSource.Default);
    }

    private static ObservationReplicationMode Resolve(bool? replicated) =>
        new(Options.Create(new WorkloadObservationReplicationOptions { Enabled = replicated }));
}

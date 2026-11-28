using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

internal static class ObservationReplicationTestMode
{
    public static IObservationReplicationMode Create(bool enabled, bool clustered = false)
    {
        var ownership = Substitute.For<IOwnershipCoordinationMode>();
        ownership.IsClustered.Returns(clustered);
        return new ObservationReplicationMode(
            Options.Create(new WorkloadObservationReplicationOptions { Enabled = enabled }),
            Options.Create(new CoordinationOptions { Clustered = clustered }), ownership);
    }
}

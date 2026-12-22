using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

internal static class ObservationReplicationTestMode
{
    public static IObservationReplicationMode Create(bool enabled) =>
        new ObservationReplicationMode(Options.Create(new WorkloadObservationReplicationOptions { Enabled = enabled }));
}

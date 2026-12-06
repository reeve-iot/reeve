using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class PooledTestBudgets
{
    public static PooledCallBudgets Defaults => With(new DeviceOnboardingServiceOptions());

    public static PooledCallBudgets With(DeviceOnboardingServiceOptions options) => With(options, new WorkloadObservationReplicationOptions());

    public static PooledCallBudgets With(WorkloadObservationReplicationOptions replication) => With(new DeviceOnboardingServiceOptions(), replication);

    public static PooledCallBudgets With(DeviceOnboardingServiceOptions options, WorkloadObservationReplicationOptions replication) =>
        new(Options.Create(options), Options.Create(replication));
}

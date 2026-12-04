using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledCallBudgets(IOptions<DeviceOnboardingServiceOptions> onboarding, IOptions<WorkloadObservationReplicationOptions> replication)
{
    public static readonly TimeSpan Discovery = PoolDeadlines.Call;

    public static readonly TimeSpan HttpEndpoint = PoolDeadlines.Call;

    public static readonly TimeSpan DrainCapture = PooledDeadlines.Over(PluginInstanceManager.DrainCaptureBudget);

    public TimeSpan OnboardingContext => PooledDeadlines.Over(onboarding.Value.ProviderContextTimeout);

    public TimeSpan OnboardingCommission => PooledDeadlines.Over(onboarding.Value.ProviderCommissionTimeout);

    public TimeSpan ObservationHandover => PooledDeadlines.Over(replication.Value.HandoverDrainTimeout);
}

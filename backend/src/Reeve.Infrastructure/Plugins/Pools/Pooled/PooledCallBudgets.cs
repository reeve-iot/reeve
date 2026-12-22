using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Onboarding;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledCallBudgets(IOptions<DeviceOnboardingServiceOptions> onboarding)
{
    public static readonly TimeSpan Discovery = PoolDeadlines.Call;

    public static readonly TimeSpan HttpEndpoint = PoolDeadlines.Call;

    public static readonly TimeSpan DrainCapture = PooledDeadlines.Over(PluginInstanceManager.DrainCaptureBudget);

    public TimeSpan OnboardingContext => PooledDeadlines.Over(onboarding.Value.ProviderContextTimeout);

    public TimeSpan OnboardingCommission => PooledDeadlines.Over(onboarding.Value.ProviderCommissionTimeout);
}

using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class PooledTestBudgets
{
    public static PooledCallBudgets Defaults => With(new DeviceOnboardingServiceOptions());

    public static PooledCallBudgets With(DeviceOnboardingServiceOptions options) => new(Options.Create(options));
}

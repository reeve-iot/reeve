using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal static class TestPoolLaunches
{
    public static PoolLaunches Child() => Of(DefaultPoolLaunch.Child);

    public static PoolLaunches None() => Of(DefaultPoolLaunch.None);

    public static PoolFailures ChildFailures() => new(Child());

    public static PoolFailures NoneFailures() => new(None());

    public static PoolLaunches Of(DefaultPoolLaunch launch, int requiredProcesses = 1) =>
        new(Options.Create(new PluginPoolsOptions { Default = new DefaultPoolOptions { Launch = launch, RequiredProcesses = requiredProcesses } }));
}

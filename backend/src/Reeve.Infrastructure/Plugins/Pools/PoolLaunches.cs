using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolLaunches(IOptions<PluginPoolsOptions> options)
{
    public bool LaunchesDefault { get; } = options.Value.Default.Launch == DefaultPoolLaunch.Child;

    public int DefaultRequiredProcesses { get; } = options.Value.Default.RequiredProcesses;

    public bool Connects(string poolId) =>
        !(string.Equals(poolId, PoolIds.Default, StringComparison.Ordinal) && LaunchesDefault);
}

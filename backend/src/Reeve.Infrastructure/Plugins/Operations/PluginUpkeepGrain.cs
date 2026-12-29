using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Plugins.Operations;

[Alias("reeve.plugins.IPluginUpkeepGrain")]
internal interface IPluginUpkeepGrain : IHomeSingletonGrain;

internal sealed class PluginUpkeepGrain(
    IApplicationClock clock,
    PluginUpkeepOperations operations,
    PluginUpkeepConsents consents,
    PluginUpkeepSignatures signatures,
    PluginPoolFollower pools,
    ILogger<PluginUpkeepGrain> logger) : HomeSingletonGrain(clock, logger), IPluginUpkeepGrain
{
    private static readonly TimeSpan Often = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan EveryMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    protected override void Configure()
    {
        signatures.Forget();
        Every("plugin operations", Often, Limited(operations.SettleAsync));
        Every("consents after updates", Often, Limited(consents.EnforceAfterEndedUpdatesAsync));
        Every("installed signatures", Often, Limited(signatures.CheckAsync));
        Every("held consents", EveryMinute, Limited(consents.RetryHeldAsync));
        Every("plugin pools", EveryMinute, Limited(pools.FollowAsync));
    }

    private static Func<CancellationToken, Task> Limited(Func<CancellationToken, Task> work) => async stopping =>
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limited.CancelAfter(Limit);
        await work(limited.Token);
    };
}

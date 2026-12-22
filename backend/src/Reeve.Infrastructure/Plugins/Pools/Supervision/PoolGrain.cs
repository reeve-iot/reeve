using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

[Alias("reeve.backend.IPoolGrain")]
internal interface IPoolGrain : IGrainWithStringKey
{
    [Alias("Apply")]
    Task<PoolApplied> Apply();
}

[PreferLocalPlacement]
internal sealed partial class PoolGrain(
    IPoolClientRoster roster,
    IPoolSupervisors supervisors,
    IPooledTypeBuilds builds,
    IPoolLossAlerts lossAlerts,
    PooledProxies proxies,
    IApplicationScopes scopes,
    IApplicationClock clock,
    ILogger<PoolGrain> logger) : Grain, IPoolGrain
{
    public static readonly TimeSpan ApplyDeadline = TimeSpan.FromSeconds(10);

    private DesiredInstances? sent;

    public async Task<PoolApplied> Apply()
    {
        var poolId = this.GetPrimaryKeyString();
        if (roster.Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) is not { } connected)
        {
            this.MigrateOnIdle();
            return new PoolApplied.NotConnected();
        }

        using var limit = new CancellationTokenSource(ApplyDeadline, clock.Time);
        var desired = await PoolDesiredSets.BuildAsync(poolId, await ReadAsync(limit.Token), builds, limit.Token);
        var held = await HeldAsync(poolId, desired.Set, limit.Token);
        var set = desired.Set with { Instances = [.. desired.Set.Instances.Where(instance => !held.Contains(instance.InstanceId))] };
        Log(poolId, set, desired.Unready);
        var observed = await supervisors.EnsureAsync(connected, set, limit.Token);
        return new PoolApplied.Observed(observed, desired.Refused, desired.Unready, [.. held]);
    }

    private async Task<DesiredInputs> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        return await PoolDesiredRows.ReadAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), cancellationToken);
    }

    private async Task<IReadOnlySet<Guid>> HeldAsync(string poolId, DesiredInstances set, CancellationToken cancellationToken)
    {
        var wanted = set.Instances.Select(instance => instance.InstanceId).ToList();
        var held = PoolMoveGate.Held(poolId, wanted, proxies.ObservedIn, new HashSet<string>());
        return held.Count == 0
            ? held
            : PoolMoveGate.Held(poolId, wanted, proxies.ObservedIn, await lossAlerts.OpenAsync(cancellationToken));
    }

    private void Log(string poolId, DesiredInstances set, IReadOnlyList<UnreadyInstance> unready)
    {
        if (sent is not null && sent.Instances.SequenceEqual(set.Instances) && sent.Unready.SequenceEqual(set.Unready))
        {
            return;
        }

        sent = set;
        LogSent(logger, poolId, set.Instances.Count);
        foreach (var instance in unready)
        {
            LogUnready(logger, instance.InstanceId, poolId, instance.Reason);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} is sent a changed desired set with {Instances} instance(s).")]
    private static partial void LogSent(ILogger logger, string poolId, int instances);

    [LoggerMessage(Level = LogLevel.Information, Message = "The plugin instance {InstanceId} is left as it is in the pool {PoolId}: {Reason}.")]
    private static partial void LogUnready(ILogger logger, Guid instanceId, string poolId, string reason);
}

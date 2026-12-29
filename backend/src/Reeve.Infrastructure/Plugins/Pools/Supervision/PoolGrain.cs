using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

[Alias("reeve.backend.IPoolGrain")]
internal interface IPoolGrain : IGrainWithStringKey
{
    [Alias("Apply")]
    Task<PoolApplied> Apply();

    [Alias("Keep")]
    Task<PoolApplied> Keep();
}

[PreferLocalPlacement]
internal sealed partial class PoolGrain(
    IPoolClientRoster roster,
    IPoolSupervisors supervisors,
    IPooledTypeBuilds builds,
    PoolCopySearch copies,
    IConfigView<PluginConfig> config,
    IApplicationScopes scopes,
    IApplicationClock clock,
    ILogger<PoolGrain> logger) : Grain, IPoolGrain
{
    public static readonly TimeSpan ApplyDeadline = TimeSpan.FromSeconds(10);

    private DesiredInstances? sent;
    private IReadOnlySet<Guid>? placed;
    private PluginConfig? settled;

    public async Task<PoolApplied> Keep()
    {
        var poolId = this.GetPrimaryKeyString();
        if (settled is null || !ReferenceEquals(settled, config.TryGet()) || ConnectedTo(poolId) is not { } connected)
        {
            return await Apply();
        }

        PoolObserved observed;
        try
        {
            using var limit = new CancellationTokenSource(ApplyDeadline, clock.Time);
            observed = await supervisors.SweepAsync(connected, limit.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotSwept(logger, exception, poolId);
            return await Apply();
        }

        return placed?.SetEquals(observed.Instances.Select(instance => instance.InstanceId)) == true
            ? new PoolApplied.Observed(observed, [], [], [])
            : await Apply();
    }

    public async Task<PoolApplied> Apply()
    {
        settled = null;
        var poolId = this.GetPrimaryKeyString();
        if (ConnectedTo(poolId) is not { } connected)
        {
            this.MigrateOnIdle();
            return new PoolApplied.NotConnected();
        }

        using var limit = new CancellationTokenSource(ApplyDeadline, clock.Time);
        var loaded = config.TryGet();
        var (inputs, pools) = await ReadAsync(limit.Token);
        var desired = await PoolDesiredSets.BuildAsync(poolId, inputs, builds, limit.Token);
        placed ??= LivingIn(await supervisors.ObserveAsync(connected, limit.Token)).ToHashSet();
        var added = desired.Set.Instances.Select(instance => instance.InstanceId).Except(placed).ToHashSet();
        var found = await copies.FindAsync(poolId, pools, added, limit.Token);
        IReadOnlyList<UnreadyInstance> unready = [.. desired.Unready, .. UnknownOf(desired.Set, found)];
        var set = new DesiredInstances([.. desired.Set.Instances.Where(instance => !found.Held.Contains(instance.InstanceId) && !found.Unknown.Contains(instance.InstanceId))])
        {
            Unready = [.. desired.Set.Unready.Concat(found.Unknown).Order()],
        };
        Log(poolId, set, unready);
        placed = null;
        var observed = await supervisors.EnsureAsync(connected, set, limit.Token);
        placed = set.Instances.Select(instance => instance.InstanceId).Concat(LivingIn(observed).Intersect(set.Unready)).ToHashSet();
        if (found.Held.Count == 0 && desired.Refused.Count == 0 && unready.Count == 0)
        {
            settled = loaded;
        }

        return new PoolApplied.Observed(observed, desired.Refused, unready, [.. found.Held]);
    }

    private ConnectedPool? ConnectedTo(string poolId) =>
        roster.Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal));

    private async Task<(DesiredInputs Inputs, IReadOnlyList<string> Pools)> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await PoolDesiredRows.ReadAsync(db, cancellationToken), await PoolDesiredRows.PoolIdsAsync(db, cancellationToken));
    }

    private static IEnumerable<Guid> LivingIn(PoolObserved observed) =>
        observed.Instances
            .Where(instance => instance.State is InstanceState.Starting or InstanceState.Running)
            .Select(instance => instance.InstanceId);

    private static IEnumerable<UnreadyInstance> UnknownOf(DesiredInstances set, PoolCopies found) =>
        set.Instances
            .Where(instance => found.Unknown.Contains(instance.InstanceId))
            .Select(instance => new UnreadyInstance(
                instance.InstanceId,
                instance.Build.PluginTypeId,
                $"it may still run in another pool, and these pools do not answer this replica: {string.Join(", ", found.SilentPools)}"));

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

    [LoggerMessage(Level = LogLevel.Debug, Message = "The supervisor of the pool {PoolId} could not be swept; the set is applied instead.")]
    private static partial void LogNotSwept(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} is sent a changed desired set with {Instances} instance(s).")]
    private static partial void LogSent(ILogger logger, string poolId, int instances);

    [LoggerMessage(Level = LogLevel.Information, Message = "The plugin instance {InstanceId} is left as it is in the pool {PoolId}: {Reason}.")]
    private static partial void LogUnready(ILogger logger, Guid instanceId, string poolId, string reason);
}

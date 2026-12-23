using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record PoolCopies(IReadOnlySet<Guid> Held, IReadOnlySet<Guid> Unknown, IReadOnlyList<string> SilentPools);

internal sealed class PoolCopySearch(
    IPoolClientRoster roster,
    IPoolSupervisors supervisors,
    IPoolLossAlerts lossAlerts,
    IPoolSiloLiveness silos,
    PooledProxies proxies,
    TimeProvider clock)
{
    public static readonly TimeSpan ObserveDeadline = TimeSpan.FromSeconds(3);

    private static readonly IReadOnlySet<Guid> None = new HashSet<Guid>();

    private static readonly IReadOnlySet<string> NoPools = new HashSet<string>();

    private abstract record Answer
    {
        public sealed record Shown(string PoolId, IReadOnlyList<ObservedInstance> Instances) : Answer;

        public sealed record Silent(string PoolId) : Answer;

        public sealed record Gone : Answer;
    }

    public async Task<PoolCopies> FindAsync(string poolId, IReadOnlyList<Guid> wanted, CancellationToken cancellationToken)
    {
        var unseen = wanted.Where(instanceId => proxies.ObservedIn(instanceId) is null).ToHashSet();
        if (unseen.Count == 0 && PoolMoveGate.Held(poolId, wanted, proxies.ObservedIn, NoPools).Count == 0)
        {
            return new PoolCopies(None, None, []);
        }

        var lost = await lossAlerts.OpenAsync(cancellationToken).ConfigureAwait(false);
        var held = PoolMoveGate.Held(poolId, wanted, proxies.ObservedIn, lost).ToHashSet();
        if (unseen.Count == 0)
        {
            return new PoolCopies(held, None, []);
        }

        var others = roster.Known().Where(other => other != poolId && !lost.Contains(other)).Order(StringComparer.Ordinal);
        var answers = await Task.WhenAll(others.Select(other => AskAsync(other, cancellationToken))).ConfigureAwait(false);
        foreach (var (other, instances) in answers.OfType<Answer.Shown>())
        {
            held.UnionWith(instances
                .Where(instance => unseen.Contains(instance.InstanceId) && PoolMoveGate.VerdictOf(poolId, (other, instance.State), lost) == MoveVerdict.Held)
                .Select(instance => instance.InstanceId));
        }

        var silent = answers.OfType<Answer.Silent>().Select(answer => answer.PoolId).ToList();
        return new PoolCopies(held, silent.Count == 0 ? None : unseen.Except(held).ToHashSet(), silent);
    }

    private async Task<Answer> AskAsync(string poolId, CancellationToken cancellationToken)
    {
        if (roster.Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) is { } connected
            && await ObserveAsync(connected, cancellationToken).ConfigureAwait(false) is { } observed)
        {
            return new Answer.Shown(poolId, observed.Instances);
        }

        return await silos.AnySiloAliveAsync(poolId, cancellationToken).ConfigureAwait(false) ? new Answer.Silent(poolId) : new Answer.Gone();
    }

    private async Task<PoolObserved?> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(ObserveDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await supervisors.ObserveAsync(pool, bound.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return null;
        }
    }
}

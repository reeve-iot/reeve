using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingTypeVerification : IPooledTypeVerification
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ConcurrentQueue<string> poolIds = new();
    private readonly ConcurrentDictionary<string, Hold> holds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Exception> refusals = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> VerifiedPools => [.. poolIds];

    public event Action<PooledTypeRefusal>? Refused
    {
        add { }
        remove { }
    }

    public Hold HoldNextVerificationIn(string poolId)
    {
        var hold = new Hold();
        holds[poolId] = hold;
        return hold;
    }

    public void RefuseIn(string poolId, Exception refusal) => refusals[poolId] = refusal;

    public async Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
    {
        poolIds.Enqueue(replica.PoolId);
        if (holds.TryRemove(replica.PoolId, out var hold))
        {
            hold.Arrived();
            await hold.Released.WaitAsync(HangGuard, cancellationToken).ConfigureAwait(false);
        }

        if (refusals.TryGetValue(replica.PoolId, out var refusal))
        {
            throw refusal;
        }
    }

    public void Forget(string pluginTypeId)
    {
    }

    internal sealed class Hold
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => reached.Task.WaitAsync(HangGuard);

        public Task Released => release.Task;

        public void Release() => release.TrySetResult();

        internal void Arrived() => reached.TrySetResult();
    }
}

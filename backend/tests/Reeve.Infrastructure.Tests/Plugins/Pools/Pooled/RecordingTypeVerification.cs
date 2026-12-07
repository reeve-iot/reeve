using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingTypeVerification : IPooledTypeVerification
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, Hold> holds = new(StringComparer.Ordinal);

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

    public async Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
    {
        if (holds.TryRemove(replica.PoolId, out var hold))
        {
            hold.Arrived();
            await hold.Released.WaitAsync(HangGuard, cancellationToken).ConfigureAwait(false);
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

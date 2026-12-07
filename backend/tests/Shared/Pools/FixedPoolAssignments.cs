using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolAssignments : IPoolAssignments
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, string> assigned = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private (string TypeId, ReadHold Hold)? held;

    public string PoolOf(string pluginTypeId)
    {
        var folded = Fold(pluginTypeId);
        ReadHold? hold = null;
        lock (gate)
        {
            if (held is { } current && current.TypeId == folded)
            {
                held = null;
                hold = current.Hold;
            }
        }

        hold?.Pass();
        return assigned.TryGetValue(folded, out var poolId) ? poolId : PoolIds.Default;
    }

    public void Assign(string pluginTypeId, string poolId) => assigned[Fold(pluginTypeId)] = poolId;

    public ReadHold HoldNextRead(string pluginTypeId)
    {
        var hold = new ReadHold();
        lock (gate)
        {
            held = (Fold(pluginTypeId), hold);
        }

        return hold;
    }

    private static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    internal sealed class ReadHold
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(false);

        public Task Reached => reached.Task.WaitAsync(HangGuard);

        public void Release() => release.Set();

        internal void Pass()
        {
            reached.TrySetResult();
            if (!release.Wait(HangGuard))
            {
                throw new TimeoutException($"The held read of the assignment was not released within {HangGuard.TotalSeconds:0} s.");
            }
        }
    }
}

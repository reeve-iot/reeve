using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolAssignments : IPoolAssignments
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, string> assigned = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private (string TypeId, ReadHold Hold)? held;

    public string? PoolOf(string pluginTypeId)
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
        return assigned.TryGetValue(folded, out var poolId) ? poolId : null;
    }

    public static readonly string[] FixtureTypeIds = ["pool-fixture", "pool-fixture-bare", "blocks-only", "reeve.virtual-devices", "lazy-dependency"];

    public static FixedPoolAssignments Placing(params string[] pluginTypeIds)
    {
        var assignments = new FixedPoolAssignments();
        foreach (var pluginTypeId in pluginTypeIds)
        {
            assignments.Assign(pluginTypeId, PoolIds.Default);
        }

        return assignments;
    }

    public void Assign(string pluginTypeId, string poolId) => assigned[Fold(pluginTypeId)] = poolId;

    public void Unassign(string pluginTypeId) => assigned.TryRemove(Fold(pluginTypeId), out _);

    public ReadHold<T> HoldNextRead<T>(string pluginTypeId, Func<Task<T>> party)
    {
        var folded = Fold(pluginTypeId);
        return new ReadHold<T>(party, hold =>
        {
            lock (gate)
            {
                held = (folded, hold);
            }
        });
    }

    private static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    internal class ReadHold
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(false);

        private protected ReadHold()
        {
        }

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

    internal sealed class ReadHold<T> : ReadHold
    {
        private readonly Func<Task<T>> party;
        private readonly Action<ReadHold> register;

        internal ReadHold(Func<Task<T>> party, Action<ReadHold> register)
        {
            this.party = party;
            this.register = register;
        }

        public Task<T> Start() => Task.Run(party);

        public void Arm() => register(this);
    }
}

using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class ScriptedOwnership(Func<string, CancellationToken, Task<IPluginConnectionLease?>> acquire) : IPluginConnectionOwnership
{
    private int calls;

    public int Calls => Volatile.Read(ref calls);

    public bool IsMultiReplica => true;

    public static ScriptedOwnership Handing(params IPluginConnectionLease?[] leases)
    {
        var next = 0;
        return new ScriptedOwnership((_, _) => Task.FromResult(leases[Interlocked.Increment(ref next) - 1]));
    }

    public static ScriptedOwnership Generating(Func<string, IPluginConnectionLease?> create) =>
        new((resourceId, _) => Task.FromResult(create(resourceId)));

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        return acquire(resourceId, cancellationToken);
    }
}

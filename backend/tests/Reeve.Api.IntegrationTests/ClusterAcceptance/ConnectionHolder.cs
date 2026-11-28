using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class ConnectionTenure(string replicaId, IPluginConnectionLease lease, long openedAt)
{
    private long lost;
    private long closed;
    private long released;

    public string ReplicaId { get; } = replicaId;

    public IPluginConnectionLease Lease { get; } = lease;

    public long OpenedAt { get; } = openedAt;

    public long? LostAt => Read(ref lost);

    public long? ClosedAt => Read(ref closed);

    public long? ReleasedAt => Read(ref released);

    internal void Lost() => Interlocked.CompareExchange(ref lost, Stopwatch.GetTimestamp(), 0);

    internal void Closed() => Interlocked.CompareExchange(ref closed, Stopwatch.GetTimestamp(), 0);

    internal void Released() => Interlocked.CompareExchange(ref released, Stopwatch.GetTimestamp(), 0);

    private static long? Read(ref long at) => Interlocked.Read(ref at) is var value and not 0 ? value : null;
}

internal sealed class ConnectionJournal
{
    private readonly object sync = new();
    private readonly List<ConnectionTenure> tenures = [];

    internal IReadOnlyList<ConnectionTenure> Tenures
    {
        get
        {
            lock (sync)
            {
                return [.. tenures];
            }
        }
    }

    internal async Task<ConnectionTenure> FirstAsync(Func<ConnectionTenure, bool> which, string because, TimeSpan? bound = null)
    {
        ConnectionTenure? found = null;
        await Waits.UntilAsync(() => (found = Tenures.FirstOrDefault(which)) is not null, because, bound);
        return found!;
    }

    internal ConnectionTenure Open(string replicaId, IPluginConnectionLease lease)
    {
        var tenure = new ConnectionTenure(replicaId, lease, Stopwatch.GetTimestamp());
        lock (sync)
        {
            tenures.Add(tenure);
        }

        return tenure;
    }
}

internal sealed class ConnectionHolder : IAsyncDisposable
{
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);

    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private int disposed;

    private ConnectionHolder(IServiceProvider host, string pluginTypeId, Guid instanceId, string resourceId, TimeSpan closeTime, ConnectionJournal journal)
    {
        ReplicaId = host.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!;
        var ownership = new PluginConnectionOwnership(
            host.GetRequiredService<IClusterMutexProvider>(),
            host.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCalls>(),
            pluginTypeId,
            instanceId);
        Key = ownership.LockKey(resourceId);
        loop = RunAsync(ownership, resourceId, closeTime, journal, stop.Token);
    }

    public string ReplicaId { get; }

    public string Key { get; }

    public static ConnectionHolder[] StartOn(IEnumerable<IServiceProvider> hosts, string resourceId, TimeSpan closeTime, ConnectionJournal journal)
    {
        var instanceId = Guid.NewGuid();
        return [.. hosts.Select(host => new ConnectionHolder(host, "acceptance-connection", instanceId, resourceId, closeTime, journal))];
    }

    public static ConnectionHolder StartOn(IServiceProvider host, Guid instanceId, string resourceId, TimeSpan closeTime, ConnectionJournal journal) =>
        new(host, "acceptance-connection", instanceId, resourceId, closeTime, journal);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        await stop.CancelAsync();
        await loop;
        stop.Dispose();
    }

    private async Task RunAsync(PluginConnectionOwnership ownership, string resourceId, TimeSpan closeTime, ConnectionJournal journal, CancellationToken cancellation)
    {
        await Task.Yield();
        while (!cancellation.IsCancellationRequested)
        {
            IPluginConnectionLease? lease = null;
            try
            {
                lease = await ownership.TryAcquireAsync(resourceId, CancellationToken.None);
            }
            catch (Exception)
            {
            }

            if (lease is null)
            {
                await DelayQuietlyAsync(RetryInterval, cancellation);
                continue;
            }

            var tenure = journal.Open(ReplicaId, lease);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (lease.Lost.UnsafeRegister(_ => lost.TrySetResult(), null))
            await using (cancellation.UnsafeRegister(_ => lost.TrySetResult(), null))
            {
                await lost.Task;
            }

            tenure.Lost();
            await Task.Delay(closeTime, CancellationToken.None);
            tenure.Closed();
            try
            {
                await lease.DisposeAsync();
            }
            catch (Exception)
            {
            }

            tenure.Released();
        }
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(delay, cancellation);
        }
        catch (OperationCanceledException)
        {
        }
    }
}

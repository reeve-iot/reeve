using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class ConnectionTenure(string replicaId, IClusterMutex mutex, long openedAt)
{
    private long lost;
    private long closed;
    private long released;

    public string ReplicaId { get; } = replicaId;

    public IClusterMutex Mutex { get; } = mutex;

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

    internal ConnectionTenure Open(string replicaId, IClusterMutex mutex)
    {
        var tenure = new ConnectionTenure(replicaId, mutex, Stopwatch.GetTimestamp());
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

    private ConnectionHolder(IServiceProvider host, string key, TimeSpan closeTime, ConnectionJournal journal)
    {
        ReplicaId = host.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!;
        Key = key;
        loop = RunAsync(host.GetRequiredService<IClusterMutexProvider>(), closeTime, journal, stop.Token);
    }

    public string ReplicaId { get; }

    public string Key { get; }

    public static ConnectionHolder[] StartOn(IEnumerable<IServiceProvider> hosts, string key, TimeSpan closeTime, ConnectionJournal journal) =>
        [.. hosts.Select(host => StartOn(host, key, closeTime, journal))];

    public static ConnectionHolder StartOn(IServiceProvider host, string key, TimeSpan closeTime, ConnectionJournal journal) =>
        new(host, key, closeTime, journal);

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

    private async Task RunAsync(IClusterMutexProvider mutexes, TimeSpan closeTime, ConnectionJournal journal, CancellationToken cancellation)
    {
        await Task.Yield();
        while (!cancellation.IsCancellationRequested)
        {
            IClusterMutex? mutex = null;
            try
            {
                mutex = await mutexes.TryAcquireAsync(Key, CancellationToken.None);
            }
            catch (Exception)
            {
            }

            if (mutex is null)
            {
                await DelayQuietlyAsync(RetryInterval, cancellation);
                continue;
            }

            var tenure = journal.Open(ReplicaId, mutex);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (mutex.Lost.UnsafeRegister(_ => lost.TrySetResult(), null))
            await using (cancellation.UnsafeRegister(_ => lost.TrySetResult(), null))
            {
                await lost.Task;
            }

            tenure.Lost();
            await Task.Delay(closeTime, CancellationToken.None);
            tenure.Closed();
            try
            {
                await mutex.DisposeAsync();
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

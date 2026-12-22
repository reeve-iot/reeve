using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal interface IHostReplicas
{
    IReadOnlyList<LiveReplica> Live { get; }

    LiveReplica? For(Guid instanceId);

    LiveReplica? Find(string replicaId);

    void Unreachable(LiveReplica replica);
}

internal sealed partial class HostReplicas(IHostObservers observers, TimeProvider clock, ILogger logger) : IHostReplicas, IDisposable
{
    public static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan PassedOver = HostRegistryTimings.RegisterInterval;

    private readonly CancellationTokenSource stopped = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, Unreached> unreachable = new(StringComparer.Ordinal);
    private IReadOnlyList<LiveReplica> registered = [];
    private Task? running;
    private bool failing;

    public IReadOnlyList<LiveReplica> Live
    {
        get
        {
            lock (gate)
            {
                var now = clock.GetUtcNow();
                return [.. registered.Where(replica => !IsPassedOver(replica, now))];
            }
        }
    }

    public LiveReplica? For(Guid instanceId) =>
        Live.MaxBy(replica => Weight(instanceId, replica.ReplicaId));

    public LiveReplica? Find(string replicaId)
    {
        lock (gate)
        {
            return registered.FirstOrDefault(replica => replica.ReplicaId == replicaId);
        }
    }

    public void Unreachable(LiveReplica replica)
    {
        lock (gate)
        {
            unreachable[replica.ReplicaId] = new Unreached(replica.Incarnation, clock.GetUtcNow());
        }
    }

    public void Start() => running ??= Task.Run(() => RunAsync(stopped.Token), CancellationToken.None);

    public async Task ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            Take(await observers.LiveAsync(cancellationToken).ConfigureAwait(false));
            if (failing)
            {
                failing = false;
                LogRecovered(logger);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (!failing)
            {
                failing = true;
                LogUnreadable(logger, exception.Message);
            }
        }
    }

    public void Dispose()
    {
        stopped.Cancel();
        stopped.Dispose();
    }

    private static ulong Weight(Guid instanceId, string replicaId) =>
        BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData([.. instanceId.ToByteArray(), .. Encoding.UTF8.GetBytes(replicaId)]));

    private void Take(LiveReplicas read)
    {
        lock (gate)
        {
            var known = read.Complete
                ? []
                : registered.Where(earlier => read.Replicas.All(replica => replica.ReplicaId != earlier.ReplicaId));
            registered = [.. read.Replicas.Concat(known).OrderBy(replica => replica.ReplicaId, StringComparer.Ordinal)];
        }
    }

    private bool IsPassedOver(LiveReplica replica, DateTimeOffset now) =>
        unreachable.TryGetValue(replica.ReplicaId, out var unreached)
        && unreached.Incarnation == replica.Incarnation
        && now - unreached.At < PassedOver;

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(ReadInterval, clock);
        try
        {
            do
            {
                await ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool cannot read the live backend replicas from its registry and keeps the list it has: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool reads the list of live backend replicas from its registry again.")]
    private static partial void LogRecovered(ILogger logger);

    private sealed record Unreached(string Incarnation, DateTimeOffset At);
}

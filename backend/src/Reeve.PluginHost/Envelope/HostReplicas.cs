using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal interface IHostReplicas : IReplicaView
{
    new IReadOnlyList<LiveReplica> Live { get; }

    LiveReplica? For(Guid instanceId, LiveReplica? except = null);

    LiveReplica? Find(string replicaId);

    void Unreachable(LiveReplica replica);

    Task ReadAsync(CancellationToken cancellationToken);

    IReadOnlyList<HostReplica> IReplicaView.Live => [.. Live.Select(ViewOf)];

    HostReplica? IReplicaView.For(Guid instanceId) => For(instanceId) is { } replica ? ViewOf(replica) : null;

    private static HostReplica ViewOf(LiveReplica replica) => new(replica.ReplicaId, replica.Incarnation, replica.EgressProxyAddress);
}

internal sealed partial class HostReplicas(IHostObservers observers, BindingHomes homes, TimeProvider clock, ILogger logger) : IHostReplicas, IDisposable
{
    public static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan PassedOver = HostRegistryTimings.RegisterInterval;

    private readonly CancellationTokenSource stopped = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, Unreached> unreachable = new(StringComparer.Ordinal);
    private IReadOnlyList<LiveReplica> registered = [];
    private Task reading = Task.CompletedTask;
    private Task? running;
    private bool complete;
    private bool failing;

    public bool Complete
    {
        get
        {
            lock (gate)
            {
                return complete;
            }
        }
    }

    public IReadOnlyList<LiveReplica> Live
    {
        get
        {
            lock (gate)
            {
                var now = clock.GetUtcNow();
                var reachable = registered.Where(replica => !IsPassedOver(replica, now)).ToList();
                return reachable.Count > 0 ? reachable : registered;
            }
        }
    }

    public LiveReplica? For(Guid instanceId, LiveReplica? except = null) =>
        ReplicaChoice.For(instanceId, Live.Where(replica => replica != except), replica => replica.ReplicaId);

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
            unreachable[replica.ReplicaId] = new Unreached(replica, clock.GetUtcNow());
        }
    }

    public void Start()
    {
        if (running is not null)
        {
            return;
        }

        var timer = new PeriodicTimer(ReadInterval, clock);
        var stop = stopped.Token;
        running = Task.Run(() => RunAsync(timer, stop), CancellationToken.None);
    }

    public Task ReadAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (reading.IsCompleted)
            {
                var stop = stopped.Token;
                reading = InstanceLoops.Run(() => ReadOnceAsync(stop));
            }

            return reading.WaitAsync(cancellationToken);
        }
    }

    public void Dispose()
    {
        stopped.Cancel();
        stopped.Dispose();
    }

    private async Task ReadOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var read = await observers.LiveAsync(cancellationToken).WaitAsync(ReadInterval, clock, cancellationToken).ConfigureAwait(false);
            homes.Settle(read);
            Take(read);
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

    private void Take(LiveReplicas read)
    {
        lock (gate)
        {
            var known = read.Complete
                ? []
                : registered.Where(earlier => read.Replicas.All(replica => replica.ReplicaId != earlier.ReplicaId));
            registered = [.. read.Replicas.Concat(known).OrderBy(replica => replica.ReplicaId, StringComparer.Ordinal)];
            complete = read.Complete;
        }
    }

    private bool IsPassedOver(LiveReplica replica, DateTimeOffset now) =>
        unreachable.TryGetValue(replica.ReplicaId, out var unreached)
        && unreached.Replica == replica
        && now - unreached.At < PassedOver;

    private async Task RunAsync(PeriodicTimer periodic, CancellationToken cancellationToken)
    {
        using var timer = periodic;
        try
        {
            do
            {
                await ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && exception is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool cannot read the live backend replicas from its registry and keeps the list it has: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool reads the list of live backend replicas from its registry again.")]
    private static partial void LogRecovered(ILogger logger);

    private sealed record Unreached(LiveReplica Replica, DateTimeOffset At);
}

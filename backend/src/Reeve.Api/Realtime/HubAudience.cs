using Microsoft.AspNetCore.SignalR;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Realtime;

public sealed partial class HubAudience<THub> : IDisposable
    where THub : Hub
{
    private static readonly string HubName = typeof(THub).Name;
    private static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly IReplicaRequests requests;
    private readonly IBackendReplicas replicas;
    private readonly TimeProvider time;
    private readonly ILogger<HubAudience<THub>> logger;
    private readonly CancellationTokenSource disposal = new();
    private readonly CancellationToken disposed;
    private readonly Lock gate = new();
    private readonly Dictionary<ReplicaProcess, Belief> believers = [];
    private int connections;
    private long revision;
    private Task telling = Task.CompletedTask;

    public HubAudience(
        IReplicaRequests requests, IBackendReplicas replicas, TimeProvider time, ILogger<HubAudience<THub>> logger)
    {
        this.requests = requests;
        this.replicas = replicas;
        this.time = time;
        this.logger = logger;
        disposed = disposal.Token;
        replicas.Changed += ForgetGonePeers;
    }

    private enum Belief
    {
        Telling,
        Quiet,
        Unsure,
    }

    public async Task ArriveAsync()
    {
        Task pending;
        lock (gate)
        {
            if (connections++ == 0)
            {
                telling = TellListening(++revision);
            }

            pending = telling;
        }

        try
        {
            await pending.WaitAsync(ConnectionWait, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogUnheard(logger, HubName, Unanswered());
        }
    }

    public void Leave()
    {
        lock (gate)
        {
            if (--connections == 0)
            {
                revision++;
            }
        }
    }

    public void RelayedBy(ReplicaProcess sender)
    {
        long told;
        lock (gate)
        {
            if (connections > 0
                || !sender.IsActiveIn(replicas)
                || (believers.TryGetValue(sender, out var belief) && belief != Belief.Unsure))
            {
                return;
            }

            believers[sender] = Belief.Telling;
            told = revision;
        }

        _ = AskToStopAsync(sender, told);
    }

    public void Dispose()
    {
        replicas.Changed -= ForgetGonePeers;
        disposal.Cancel();
        disposal.Dispose();
    }

    private Task TellListening(long told)
    {
        ReplicaProcess[] peers = [.. believers.Keys];
        foreach (var peer in peers)
        {
            believers[peer] = Belief.Unsure;
        }

        return peers.Length == 0
            ? Task.CompletedTask
            : Task.Run(() => Task.WhenAll(peers.Select(peer => TellListeningAsync(peer, told))));
    }

    private async Task TellListeningAsync(ReplicaProcess peer, long told)
    {
        try
        {
            while (StillToTell(peer, told))
            {
                switch (await AskAsync(peer, told, hasClients: true).ConfigureAwait(false))
                {
                    case ReplicaAnswer<HubAudienceHeard>.NoAnswer:
                        await Task.Delay(RetryDelay, time, disposed).ConfigureAwait(false);
                        break;
                    default:
                        Forget(peer, told);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (disposed.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogTellingFailed(logger, exception, HubName, peer.ReplicaId);
        }
    }

    private async Task AskToStopAsync(ReplicaProcess peer, long told)
    {
        try
        {
            var answer = await AskAsync(peer, told, hasClients: false).ConfigureAwait(false);
            lock (gate)
            {
                if (revision != told || !believers.ContainsKey(peer))
                {
                    return;
                }

                switch (answer)
                {
                    case ReplicaAnswer<HubAudienceHeard>.Answered:
                        believers[peer] = Belief.Quiet;
                        break;
                    case ReplicaAnswer<HubAudienceHeard>.Gone:
                        believers.Remove(peer);
                        break;
                    default:
                        believers[peer] = Belief.Unsure;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (disposed.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogTellingFailed(logger, exception, HubName, peer.ReplicaId);
            lock (gate)
            {
                if (revision == told && believers.ContainsKey(peer))
                {
                    believers[peer] = Belief.Unsure;
                }
            }
        }
    }

    private Task<ReplicaAnswer<HubAudienceHeard>> AskAsync(ReplicaProcess peer, long told, bool hasClients)
    {
        var self = replicas.Self;
        return requests.AskAsync<HubAudienceChanged, HubAudienceHeard>(
            peer.ReplicaId,
            new HubAudienceChanged(self.ReplicaId, self.StartedAt, HubName, told, hasClients, peer.StartedAt),
            AnswerTimeout,
            disposed);
    }

    private bool StillToTell(ReplicaProcess peer, long told)
    {
        lock (gate)
        {
            return revision == told && believers.ContainsKey(peer);
        }
    }

    private void Forget(ReplicaProcess peer, long told)
    {
        lock (gate)
        {
            if (revision == told)
            {
                believers.Remove(peer);
            }
        }
    }

    private string Unanswered()
    {
        lock (gate)
        {
            return string.Join(", ", believers.Keys.Select(peer => peer.ReplicaId).Order(StringComparer.Ordinal));
        }
    }

    private void ForgetGonePeers()
    {
        lock (gate)
        {
            foreach (var gone in believers.Keys.Where(peer => !peer.IsActiveIn(replicas)).ToList())
            {
                believers.Remove(gone);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Hub}: a connection goes on although the replicas {Replicas} have not answered that they send live updates here; it may miss updates from them until they do.")]
    private static partial void LogUnheard(ILogger logger, string hub, string replicas);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Hub}: the replica {ReplicaId} could not be told whether this replica has clients.")]
    private static partial void LogTellingFailed(ILogger logger, Exception exception, string hub, string replicaId);
}

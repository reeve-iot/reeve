using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class PoolCallbackSessions(
    IReplicaRequestRelay relay,
    ReplicaEligibility eligibility,
    TimeProvider time,
    ILogger<PoolCallbackSessions> logger) : IRemoteRefreshObserver
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Held> sessions = [];

    private readonly TimeSpan deliveryBound = RequiredBound(relay);

    public ReplicaProcess Local => relay.Local;

    public void Hold(Guid sessionId, Guid? hostProcessId, string poolId, IPoolCallbackReceiver receiver, TimeSpan? bound = null)
    {
        lock (gate)
        {
            sessions[sessionId] = new Held(sessionId, hostProcessId, poolId, receiver, bound ?? deliveryBound);
        }
    }

    public bool AnswerFits(string? body) =>
        relay.AnswerSize(PoolCallbackWire.WriteAnswer(new PoolCallbackAnswer(PoolCallbackStatus.Ok, body))) <= relay.MaxPayloadBytes;

    public bool Release(Guid sessionId) => Take(sessionId) is not null;

    public void End(Guid sessionId)
    {
        if (Take(sessionId) is { } held)
        {
            EndOutside(held);
        }
    }

    public void OnRefreshed(RemoteRefresh refresh)
    {
        Held[] ended;
        lock (gate)
        {
            ended = [.. sessions.Values.Where(held => !NamesHost(refresh, held))];
            foreach (var held in ended)
            {
                sessions.Remove(held.SessionId);
            }
        }

        foreach (var held in ended)
        {
            EndOutside(held);
        }
    }

    public async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        PoolCallbackRequest request;
        try
        {
            request = PoolCallbackWire.ReadRequest(payload);
        }
        catch (JsonException)
        {
            return PoolCallbackWire.Of(PoolCallbackStatus.Unreadable);
        }

        var (held, refusal) = Claim(request);
        return held is null ? PoolCallbackWire.Of(refusal!) : await DeliverAsync(held, request, cancellationToken).ConfigureAwait(false);
    }

    private static bool NamesHost(RemoteRefresh refresh, Held held) =>
        held.HostProcessId is null || (refresh.PoolHostProcesses.TryGetValue(held.PoolId, out var host) && host == held.HostProcessId);

    private (Held? Held, string? Refusal) Claim(PoolCallbackRequest request)
    {
        if (!string.Equals(request.Build, PoolBuild.Current, StringComparison.Ordinal))
            return (null, PoolCallbackStatus.BuildMismatch);
        if (!eligibility.IsEligible)
            return (EndFenced(request), PoolCallbackStatus.Fenced);
        if (request.ProcessId != relay.Local.ProcessId)
            return (null, PoolCallbackStatus.UnknownSession);
        return Advance(request);
    }

    private Held? EndFenced(PoolCallbackRequest request)
    {
        if (request.ProcessId == relay.Local.ProcessId)
        {
            End(request.SessionId);
        }

        return null;
    }

    private static TimeSpan RequiredBound(IReplicaRequestRelay relay) =>
        PoolCallbackBudget.DeliveryBound(relay.SendOverhead) is { } bound && bound > TimeSpan.Zero
            ? bound
            : throw new InvalidOperationException("The relay's send overhead leaves no time to deliver a pool callback to a viewer: the callback budget has to be longer than the overhead.");

    private (Held? Held, string? Refusal) Advance(PoolCallbackRequest request)
    {
        Held? gap = null;
        lock (gate)
        {
            if (!sessions.TryGetValue(request.SessionId, out var held))
                return (null, PoolCallbackStatus.UnknownSession);
            if (request.Sequence == held.Last + 1)
            {
                held.Last = request.Sequence;
                return (held, null);
            }

            sessions.Remove(request.SessionId);
            gap = held;
        }

        EndOutside(gap);
        return (null, PoolCallbackStatus.OutOfOrder);
    }

    private async Task<string> DeliverAsync(Held held, PoolCallbackRequest request, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(held.Bound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            var body = await held.Receiver.ReceiveAsync(request.Body, linked.Token).ConfigureAwait(false);
            return PoolCallbackWire.WriteAnswer(new PoolCallbackAnswer(PoolCallbackStatus.Ok, body));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            return Ended(held, PoolCallbackStatus.Late);
        }
        catch (Exception exception)
        {
            LogReceiverFailed(logger, exception);
            return Ended(held, PoolCallbackStatus.Failed);
        }
    }

    private string Ended(Held held, string status)
    {
        if (Take(held.SessionId) is { } taken)
        {
            EndOutside(taken);
        }

        return PoolCallbackWire.Of(status);
    }

    private Held? Take(Guid sessionId)
    {
        lock (gate)
        {
            return sessions.Remove(sessionId, out var held) ? held : null;
        }
    }

    private void EndOutside(Held held)
    {
        Task task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(() => EndBoundedAsync(held), CancellationToken.None);
        }

        _ = task.ContinueWith(
            finished => LogEndFailed(logger, finished.Exception!.GetBaseException()),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task EndBoundedAsync(Held held)
    {
        using var bound = new CancellationTokenSource(Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.PooledWebRtcSession.CloseBound, time);
        await held.Receiver.EndAsync(bound.Token).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The receiver of a pool callback failed; its session ends.")]
    private static partial void LogReceiverFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The receiver of a pool callback session failed to end it.")]
    private static partial void LogEndFailed(ILogger logger, Exception exception);

    private sealed class Held(Guid sessionId, Guid? hostProcessId, string poolId, IPoolCallbackReceiver receiver, TimeSpan bound)
    {
        public Guid SessionId { get; } = sessionId;

        public Guid? HostProcessId { get; } = hostProcessId;

        public string PoolId { get; } = poolId;

        public IPoolCallbackReceiver Receiver { get; } = receiver;

        public TimeSpan Bound { get; } = bound;

        public long Last { get; set; }
    }
}

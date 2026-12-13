using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RemoteWebRtcHostSessions(
    IReplicaRequestRelay relay,
    Lazy<IPluginInstanceManager> plugins,
    TimeProvider time,
    ILoggerFactory loggerFactory) : IForwardHostTargets, IRemoteRefreshObserver, IHostedService
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Held> sessions = [];
    private readonly HashSet<Task> closing = [];
    private readonly ILogger logger = loggerFactory.CreateLogger<RemoteWebRtcHostSessions>();

    public bool Handles(string target) => target is CameraTargets.Open or CameraTargets.Send or CameraTargets.Close;

    public Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken) => request.Target switch
    {
        CameraTargets.Open => OpenAsync(request, cancellationToken),
        CameraTargets.Send => SendAsync(request, cancellationToken),
        _ => CloseAsync(request),
    };

    public void OnRefreshed(RemoteRefresh refresh)
    {
        Held[] ended;
        lock (gate)
        {
            ended = [.. sessions.Values.Where(held => !refresh.RunningProcesses.Contains(held.Forwarder.ProcessId))];
            foreach (var held in ended)
            {
                sessions.Remove(held.SessionId);
            }
        }

        foreach (var held in ended)
        {
            held.Sink.MarkOver();
            CloseOutside(held, notifyForwarder: true);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (gate)
        {
            pending = [.. closing];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(PooledWebRtcSession.CloseBound, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            LogClosesLeft(logger, pending.Count(task => !task.IsCompleted));
        }
    }

    private async Task<JsonElement> OpenAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        var open = request.Body.Deserialize(PoolForwardJsonContext.Default.RemoteWebRtcOpenRequest)
            ?? throw new JsonException("A WebRTC open carried no request.");
        var source = plugins.Value.GetPlugin(request.InstanceId) is { } plugin
            ? PluginCapabilities.Of<ICameraWebRtcSource>(plugin) as PooledWebRtcSource
            : null;
        if (source is null)
        {
            throw new PoolCallException(PluginCallCodes.PluginNotSupported, "The plugin instance does not negotiate WebRTC.");
        }

        if (open.SessionId == Guid.Empty)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, "A WebRTC open names no session id.");
        }

        var sink = new RemoteSignalSink(relay, open.Forwarder, open.SessionId, Ended, loggerFactory.CreateLogger<RemoteSignalSink>());
        var held = Add(new Held(open.SessionId, request.InstanceId, open.Forwarder, sink));
        CameraWebRtcOpening opening;
        try
        {
            opening = await source.OpenAsync(open.SourceId, open.SessionId, sink, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Remove(open.SessionId);
            throw;
        }

        return await AnsweredAsync(held, opening).ConfigureAwait(false);
    }

    private async Task<JsonElement> AnsweredAsync(Held held, CameraWebRtcOpening opening)
    {
        if (opening.Session is not { } session)
        {
            Remove(held.SessionId);
            return Written(new WebRtcOpenAnswer(false, CameraWireMapping.ToWire(opening.Reason), opening.Detail));
        }

        if (held.Attach(session))
        {
            return Written(new WebRtcOpenAnswer(true, CameraEndReasonWire.Unknown, null));
        }

        await DisposeAsync(session).ConfigureAwait(false);
        return Written(new WebRtcOpenAnswer(false, CameraEndReasonWire.Unknown, "The session was closed while it opened."));
    }

    private async Task<JsonElement> SendAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        var send = request.Body.Deserialize(PoolPluginJson.Default.WebRtcSendRequest)
            ?? throw new JsonException("A WebRTC send carried no request.");
        var session = Find(send.SessionId, request.InstanceId)?.Session
            ?? throw Unknown();
        await session.SendAsync(CameraWireMapping.ToSdk(send.Signal), cancellationToken).ConfigureAwait(false);
        return Empty();
    }

    private async Task<JsonElement> CloseAsync(PoolForwardRequest request)
    {
        var reference = request.Body.Deserialize(PoolPluginJson.Default.WebRtcSessionRef)
            ?? throw new JsonException("A WebRTC close carried no request.");
        var held = Find(reference.SessionId, request.InstanceId) ?? throw Unknown();
        Remove(held.SessionId);
        held.Sink.MarkOver();
        if (held.Close() is { } session)
        {
            await DisposeAsync(session).ConfigureAwait(false);
        }

        return Empty();
    }

    private Held Add(Held held)
    {
        lock (gate)
        {
            return sessions.TryAdd(held.SessionId, held)
                ? held
                : throw new PoolCallException(PoolCallCodes.MalformedRequest, "The host already holds a WebRTC session with that id.");
        }
    }

    private Held? Find(Guid sessionId, Guid instanceId)
    {
        lock (gate)
        {
            return sessions.TryGetValue(sessionId, out var held) && held.InstanceId == instanceId ? held : null;
        }
    }

    private Held? Remove(Guid sessionId)
    {
        lock (gate)
        {
            return sessions.Remove(sessionId, out var held) ? held : null;
        }
    }

    private void Ended(Guid sessionId, bool notifyForwarder)
    {
        if (Remove(sessionId) is { } held)
        {
            CloseOutside(held, notifyForwarder);
        }
    }

    private void CloseOutside(Held held, bool notifyForwarder)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            closing.Add(finished.Task);
        }

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => CloseAsync(held, notifyForwarder, finished), CancellationToken.None);
        }
    }

    private async Task CloseAsync(Held held, bool notifyForwarder, TaskCompletionSource finished)
    {
        try
        {
            if (notifyForwarder)
            {
                await held.Sink.SendEndAsync().ConfigureAwait(false);
            }

            if (held.Close() is { } session)
            {
                await DisposeAsync(session).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (gate)
            {
                closing.Remove(finished.Task);
            }

            finished.SetResult();
        }
    }

    private async Task DisposeAsync(ICameraWebRtcSession session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception);
        }
    }

    private static PoolCallException Unknown() =>
        new(PoolForwardCodes.Gone, "The host holds no WebRTC session with that id.");

    private static JsonElement Empty() => JsonSerializer.SerializeToElement(new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty);

    private static JsonElement Written(WebRtcOpenAnswer answer) => JsonSerializer.SerializeToElement(answer, PoolPluginJson.Default.WebRtcOpenAnswer);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Open} closes of WebRTC sessions were still running when the host stopped waiting for them; the pool ends those sessions with its binding.")]
    private static partial void LogClosesLeft(ILogger logger, int open);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing a WebRTC session for a replica that holds its viewer failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception);

    private sealed class Held(Guid sessionId, Guid instanceId, ReplicaProcess forwarder, RemoteSignalSink sink)
    {
        private readonly Lock gate = new();
        private ICameraWebRtcSession? session;
        private bool closed;

        public Guid SessionId { get; } = sessionId;

        public Guid InstanceId { get; } = instanceId;

        public ReplicaProcess Forwarder { get; } = forwarder;

        public RemoteSignalSink Sink { get; } = sink;

        public ICameraWebRtcSession? Session
        {
            get
            {
                lock (gate)
                {
                    return closed ? null : session;
                }
            }
        }

        public bool Attach(ICameraWebRtcSession opened)
        {
            lock (gate)
            {
                if (closed)
                {
                    return false;
                }

                session = opened;
                return true;
            }
        }

        public ICameraWebRtcSession? Close()
        {
            lock (gate)
            {
                closed = true;
                var taken = session;
                session = null;
                return taken;
            }
        }
    }
}

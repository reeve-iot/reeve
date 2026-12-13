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
            CloseOutside(held);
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

        await Task.WhenAll(pending).WaitAsync(PooledWebRtcSession.CloseBound, cancellationToken).ConfigureAwait(false);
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

        var held = Add(new Held(open.SessionId, request.InstanceId, open.Forwarder));
        var sink = new RemoteSignalSink(relay, open.Forwarder, open.SessionId, Ended, loggerFactory.CreateLogger<RemoteSignalSink>());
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

    private void Ended(Guid sessionId)
    {
        if (Remove(sessionId) is { } held)
        {
            CloseOutside(held);
        }
    }

    private void CloseOutside(Held held)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            closing.Add(finished.Task);
        }

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => CloseAsync(held, finished), CancellationToken.None);
        }
    }

    private async Task CloseAsync(Held held, TaskCompletionSource finished)
    {
        try
        {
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing a WebRTC session for a replica that holds its viewer failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception);

    private sealed class Held(Guid sessionId, Guid instanceId, ReplicaProcess forwarder)
    {
        private readonly Lock gate = new();
        private ICameraWebRtcSession? session;
        private bool closed;

        public Guid SessionId { get; } = sessionId;

        public Guid InstanceId { get; } = instanceId;

        public ReplicaProcess Forwarder { get; } = forwarder;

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

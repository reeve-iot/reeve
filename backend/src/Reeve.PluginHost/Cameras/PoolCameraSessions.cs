using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Cameras;

internal sealed partial class PoolCameraSessions(Guid instanceId, HostCalls calls, ILogger logger)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private bool closed;

    public async Task<WebRtcOpenAnswer> OpenAsync(ICameraWebRtcSource source, string sourceId, Guid sessionId, PoolRoute.Binding viewer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Reserve(sessionId, viewer);
        CameraWebRtcOpening opening;
        try
        {
            opening = await source.OpenWebRtcSessionAsync(sourceId, new CameraWebRtcSessionOptions(), entry.Sink, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Forget(sessionId, entry);
            throw;
        }

        if (opening.Session is not { } session)
        {
            Forget(sessionId, entry);
            return new WebRtcOpenAnswer(false, CameraWireMapping.ToWire(opening.Reason), PoolCallLimits.CutMessage(opening.Detail));
        }

        var kept = Keep(sessionId, entry, session, cancellationToken);
        if (kept != Kept.Yes)
        {
            entry.Sink.End();
            await DisposeSessionAsync(sessionId, session).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw kept == Kept.TableClosed
                ? new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.")
                : new PoolCallException(PluginCallCodes.SessionUnknown, $"The instance {instanceId:N} no longer holds the WebRTC session {sessionId:N}.");
        }

        return new WebRtcOpenAnswer(true, CameraEndReasonWire.Unknown, null);
    }

    public async Task SendAsync(Guid sessionId, SignalWire signal, CancellationToken cancellationToken)
    {
        ICameraWebRtcSession? session;
        lock (gate)
        {
            session = entries.TryGetValue(sessionId, out var entry) ? entry.Session : null;
        }

        if (session is null)
        {
            throw new PoolCallException(PluginCallCodes.SessionUnknown, $"The instance {instanceId:N} holds no WebRTC session {sessionId:N}.");
        }

        await session.SendAsync(CameraWireMapping.ToSdk(signal), cancellationToken).ConfigureAwait(false);
    }

    public async Task CloseAsync(Guid sessionId)
    {
        Entry? entry;
        lock (gate)
        {
            if (!entries.Remove(sessionId, out entry))
            {
                return;
            }
        }

        entry.Sink.End();
        if (entry.Session is { } session)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync(TeardownClock clock)
    {
        List<(Guid SessionId, Entry Entry)> held;
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            closed = true;
            held = entries.Select(pair => (pair.Key, pair.Value)).ToList();
            entries.Clear();
        }

        clock.Enter("the WebRTC sessions");
        foreach (var (_, entry) in held)
        {
            entry.Sink.End();
        }

        foreach (var (sessionId, entry) in held)
        {
            if (entry.Session is { } session)
            {
                await DisposeSessionAsync(sessionId, session).ConfigureAwait(false);
            }
        }
    }

    private Entry Reserve(Guid sessionId, PoolRoute.Binding viewer)
    {
        var sink = new PoolSignalSink(instanceId, sessionId, viewer, calls, BackendLostSession, logger);
        var entry = new Entry(sink);
        lock (gate)
        {
            if (closed)
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");
            }

            if (!entries.TryAdd(sessionId, entry))
            {
                throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, $"The instance {instanceId:N} already holds the WebRTC session {sessionId:N}.");
            }
        }

        return entry;
    }

    private void Forget(Guid sessionId, Entry entry)
    {
        lock (gate)
        {
            if (entries.TryGetValue(sessionId, out var current) && ReferenceEquals(current, entry))
            {
                entries.Remove(sessionId);
            }
        }

        entry.Sink.End();
    }

    private Kept Keep(Guid sessionId, Entry entry, ICameraWebRtcSession session, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!closed && !cancellationToken.IsCancellationRequested && !entry.Sink.HasEnded && entries.TryGetValue(sessionId, out var current) && ReferenceEquals(current, entry))
            {
                entry.Session = session;
                return Kept.Yes;
            }

            if (entries.TryGetValue(sessionId, out var held) && ReferenceEquals(held, entry))
            {
                entries.Remove(sessionId);
            }

            return closed ? Kept.TableClosed : Kept.SessionGone;
        }
    }

    private void BackendLostSession(Guid sessionId) =>
        PluginCalls.Observed(
            Task.Run(() => PluginCalls.RunAsync(_ => CloseAsync(sessionId), CancellationToken.None)),
            exception => LogCloseAfterBackendLostFailed(logger, exception, sessionId));

    private async Task DisposeSessionAsync(Guid sessionId, ICameraWebRtcSession session)
    {
        try
        {
            await PluginCalls.RunAsync(_ => session.DisposeAsync().AsTask(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception, sessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the WebRTC session {SessionId} failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the WebRTC session {SessionId} after the backend dropped it failed.")]
    private static partial void LogCloseAfterBackendLostFailed(ILogger logger, Exception exception, Guid sessionId);

    private enum Kept
    {
        Yes,
        TableClosed,
        SessionGone,
    }

    private sealed class Entry(PoolSignalSink sink)
    {
        public PoolSignalSink Sink { get; } = sink;

        public ICameraWebRtcSession? Session { get; set; }
    }
}

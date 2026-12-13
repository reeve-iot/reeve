using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RemoteWebRtcSession(
    IPooledInstance owner,
    PoolCallbackSessions callbacks,
    Guid sessionId,
    ICameraSignalSink viewer,
    ILogger logger) : ICameraWebRtcSession, IPoolCallbackReceiver
{
    private int ended;
    private int disposed;

    public async Task<string?> ReceiveAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var signal = CameraWireMapping.ToSdk(body.Deserialize(PoolPluginJson.Default.SignalWire)
            ?? throw new JsonException("A WebRTC callback carried no signal."));
        if (signal.Kind == CameraSignalKind.End)
        {
            Interlocked.Exchange(ref ended, 1);
            callbacks.Release(sessionId);
        }

        await viewer.RaiseAsync(signal, cancellationToken).ConfigureAwait(false);
        return null;
    }

    public async Task EndAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref ended, 1) != 0)
        {
            return;
        }

        try
        {
            await viewer.RaiseAsync(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogViewerFailed(logger, exception, owner.InstanceId);
        }
        catch (OperationCanceledException)
        {
            LogViewerFailed(logger, new TimeoutException("The viewer did not take the end of the session in time."), owner.InstanceId);
        }

        CloseInBackground();
    }

    public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref ended) != 0)
        {
            return;
        }

        try
        {
            await owner.CallAsync(
                CameraTargets.Send,
                new WebRtcSendRequest(owner.InstanceId, sessionId, CameraWireMapping.ToWire(signal)),
                PoolPluginJson.Default.WebRtcSendRequest,
                PoolProtocolJson.Default.PoolEmpty,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code is PoolForwardCodes.Gone or PoolForwardCodes.NotHost)
        {
            callbacks.End(sessionId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        callbacks.Release(sessionId);
        if (Interlocked.Exchange(ref ended, 1) == 0)
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    public void CloseInBackground()
    {
        Task task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(CloseAsync, CancellationToken.None);
        }

        _ = task.ContinueWith(
            finished => LogViewerFailed(logger, finished.Exception!.GetBaseException(), owner.InstanceId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task CloseAsync()
    {
        try
        {
            await owner.CallAsync(
                CameraTargets.Close,
                new WebRtcSessionRef(owner.InstanceId, sessionId),
                PoolPluginJson.Default.WebRtcSessionRef,
                PoolProtocolJson.Default.PoolEmpty,
                PooledWebRtcSession.CloseBound,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code is PoolForwardCodes.Gone)
        {
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, owner.InstanceId, sessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the WebRTC session {SessionId:N} of the plugin instance {InstanceId:N} on the host of its pool failed; one of the instance's 48 session slots stays held at the host until the plugin's binding ends.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid instanceId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The viewer of a WebRTC session of the plugin instance {InstanceId:N} failed to take the end of the session.")]
    private static partial void LogViewerFailed(ILogger logger, Exception exception, Guid instanceId);
}

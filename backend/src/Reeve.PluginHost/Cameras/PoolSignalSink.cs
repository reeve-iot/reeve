using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Cameras;

internal sealed partial class PoolSignalSink(Guid instanceId, Guid sessionId, PoolRoute.Binding viewer, HostCalls calls, Action<Guid> backendLostSession, ILogger logger) : ICameraSignalSink
{
    private int ended;

    public bool HasEnded => Volatile.Read(ref ended) != 0;

    public void End() => Volatile.Write(ref ended, 1);

    public async ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        if (HasEnded)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await calls.OrderedAsync(
                CameraHostTargets.Signal,
                new CameraSignalRequest(instanceId, sessionId, CameraWireMapping.ToWire(signal)),
                PoolPluginJson.Default.CameraSignalRequest,
                PoolProtocolJson.Default.PoolEmpty,
                viewer,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            End();
        }
        catch (HostCallFailedException failure) when (BackendLost(failure.Code))
        {
            End();
            backendLostSession(sessionId);
        }
        catch (Exception exception)
        {
            LogRaiseFailed(logger, sessionId, exception is HostCallFailedException failure ? failure.Code : exception.GetType().Name);
        }
    }

    private bool BackendLost(string code) =>
        code == HandleCodes.Unknown || (viewer.HomeHint is not null && code is PluginCallCodes.InstanceUnknown or PoolCallCodes.SessionEnded);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A signal of the WebRTC session {SessionId} could not be delivered to the backend ({Failure}) and was dropped.")]
    private static partial void LogRaiseFailed(ILogger logger, Guid sessionId, string failure);
}

using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed partial class PooledWebRtcSession(
    IPooledInstance owner,
    PooledViewerSeat seat,
    Guid sessionId,
    PooledHandles handles,
    ILogger logger) : ICameraWebRtcSession
{
    public static readonly TimeSpan CloseBound = TimeSpan.FromSeconds(10);

    private readonly PooledBinding binding = seat.Binding;
    private int disposed;

    public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        if (binding.Ended.IsCancellationRequested)
        {
            return;
        }

        await owner.CallAsync(
            CameraTargets.Send,
            new WebRtcSendRequest(owner.InstanceId, sessionId, CameraWireMapping.ToWire(signal)),
            PoolPluginJson.Default.WebRtcSendRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (!binding.Ended.IsCancellationRequested)
        {
            await CloseInPoolAsync(owner, sessionId, logger).ConfigureAwait(false);
        }

        try
        {
            await handles.CloseAsync(binding, sessionId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, owner.InstanceId);
        }
        finally
        {
            seat.Dispose();
        }
    }

    internal static async Task CloseInPoolAsync(IPooledInstance owner, Guid sessionId, ILogger logger)
    {
        try
        {
            await owner.CallAsync(
                CameraTargets.Close,
                new WebRtcSessionRef(owner.InstanceId, sessionId),
                PoolPluginJson.Default.WebRtcSessionRef,
                PoolProtocolJson.Default.PoolEmpty,
                CloseBound,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, owner.InstanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing a WebRTC session of the plugin instance {InstanceId:N} failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid instanceId);
}

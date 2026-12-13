using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class RemoteWebRtcSource(
    IPooledInstance owner,
    RemoteEntry entry,
    PoolCallbackSessions callbacks,
    ILoggerFactory loggerFactory) : ICameraWebRtcSource
{
    private readonly ILogger logger = loggerFactory.CreateLogger<RemoteWebRtcSession>();

    public async ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid();
        var session = new RemoteWebRtcSession(owner, callbacks, sessionId, sink, logger);
        callbacks.Hold(sessionId, entry.Host.ProcessId, entry.PoolId, session);
        WebRtcOpenAnswer answer;
        try
        {
            answer = await owner.CallAsync(
                CameraTargets.Open,
                new RemoteWebRtcOpenRequest(callbacks.Local, deviceSourceId, sessionId),
                PoolForwardJsonContext.Default.RemoteWebRtcOpenRequest,
                PoolPluginJson.Default.WebRtcOpenAnswer,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            callbacks.Release(sessionId);
            if (MayHaveRun(exception))
            {
                session.CloseInBackground();
            }

            throw;
        }

        if (answer.Opened)
        {
            return CameraWebRtcOpening.Open(session);
        }

        callbacks.Release(sessionId);
        return new CameraWebRtcOpening(null, CameraWireMapping.ToSdk(answer.Reason), PoolCallLimits.CutMessage(answer.Detail));
    }

    async ValueTask<bool> ICameraWebRtcSource.CanNegotiateAsync(string deviceSourceId, CancellationToken cancellationToken)
    {
        var answer = await owner.CallAsync(
            CameraTargets.CanNegotiate,
            new CameraSourceRequest(owner.InstanceId, deviceSourceId),
            PoolPluginJson.Default.CameraSourceRequest,
            PoolPluginJson.Default.CanNegotiateAnswer,
            PooledCameraReads.Bound,
            cancellationToken).ConfigureAwait(false);
        return answer.Value;
    }

    private static bool MayHaveRun(Exception exception) =>
        exception is TimeoutException or OperationCanceledException
        || exception is PooledPluginCallException { Code: PoolForwardCodes.Failed };
}

using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed class PooledWebRtcSource(IPooledInstance owner, Func<PooledBinding?> currentBinding, PooledHandles handles, ILoggerFactory loggerFactory) : ICameraWebRtcSource
{
    public const int MaxSessionsPerInstance = 48;

    private static readonly PooledHandleCap SessionCap = new("webrtc-sessions", MaxSessionsPerInstance);

    private readonly ILogger sinkLogger = loggerFactory.CreateLogger<PooledSignalSink>();
    private readonly ILogger sessionLogger = loggerFactory.CreateLogger<PooledWebRtcSession>();

    public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken = default) =>
        OpenAsync(deviceSourceId, Guid.NewGuid(), sink, cancellationToken);

    internal async ValueTask<CameraWebRtcOpening> OpenAsync(
        string deviceSourceId,
        Guid sessionId,
        ICameraSignalSink sink,
        CancellationToken cancellationToken)
    {
        var binding = currentBinding();
        if (binding is null || binding.Ended.IsCancellationRequested)
        {
            throw owner.Failures.PoolNotRunning(owner.PoolForFailures, owner.PluginTypeId);
        }

        var pooledSink = new PooledSignalSink(sink, binding, owner.TimeProvider, sinkLogger);
        try
        {
            handles.Open(binding, sessionId, pooledSink, closeWhenIdle: false, SessionCap);
        }
        catch (PoolCallException exception) when (exception.Code == HostFaultCodes.LimitReached)
        {
            return CameraWebRtcOpening.Refused(CameraEndReason.OutOfResources, "The camera plugin holds its limit of WebRTC sessions");
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            throw owner.Failures.PoolNotRunning(owner.PoolForFailures, owner.PluginTypeId);
        }
        catch (PoolCallException exception)
        {
            throw owner.Failures.Map(exception, owner.PoolForFailures, owner.PluginTypeId);
        }

        WebRtcOpenAnswer answer;
        try
        {
            answer = await owner.CallAsync(
                CameraTargets.Open,
                new WebRtcOpenRequest(owner.InstanceId, deviceSourceId, sessionId),
                PoolPluginJson.Default.WebRtcOpenRequest,
                PoolPluginJson.Default.WebRtcOpenAnswer,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await handles.CloseAsync(binding, sessionId).ConfigureAwait(false);
            if (exception is not PooledPluginCallException { Code: PoolCallCodes.SessionEnded })
            {
                CloseInBackground(sessionId);
            }

            throw;
        }

        if (!answer.Opened)
        {
            await handles.CloseAsync(binding, sessionId).ConfigureAwait(false);
            return new CameraWebRtcOpening(null, CameraWireMapping.ToSdk(answer.Reason), PoolCallLimits.CutMessage(answer.Detail));
        }

        if (binding.Ended.IsCancellationRequested || !pooledSink.Activate())
        {
            await handles.CloseAsync(binding, sessionId).ConfigureAwait(false);
            CloseInBackground(sessionId);
            throw owner.Failures.PoolNotRunning(owner.PoolForFailures, owner.PluginTypeId);
        }

        return CameraWebRtcOpening.Open(new PooledWebRtcSession(owner, binding, sessionId, handles, sessionLogger));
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

    private void CloseInBackground(Guid sessionId) =>
        _ = Task.Run(() => PooledWebRtcSession.CloseInPoolAsync(owner, sessionId, sessionLogger));
}

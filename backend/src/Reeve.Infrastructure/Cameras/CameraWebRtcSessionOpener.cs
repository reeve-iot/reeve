using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras;

public interface ICameraWebRtcSessionOpener
{
    Task<bool> CanNegotiateAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken);

    Task<CameraWebRtcOpening> OpenAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken);
}

public sealed class CameraWebRtcSessionOpener(
    IPluginInstanceManager pluginInstanceManager,
    ILogger<CameraWebRtcSessionOpener>? logger = null) : ICameraWebRtcSessionOpener
{
    public async Task<bool> CanNegotiateAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<ICameraWebRtcSource>(pluginInstanceManager.GetPlugin(pluginInstanceId)) is not { } source)
        {
            return false;
        }

        try
        {
            return await source.CanNegotiateAsync(deviceSourceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception,
                "Plugin instance {InstanceId} failed to answer whether {SourceId} negotiates.",
                pluginInstanceId, deviceSourceId);
            return false;
        }
    }

    public async Task<CameraWebRtcOpening> OpenAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<ICameraWebRtcSource>(pluginInstanceManager.GetPlugin(pluginInstanceId)) is not { } source)
        {
            return CameraWebRtcOpening.NotSupported;
        }

        try
        {
            return await source
                .OpenWebRtcSessionAsync(deviceSourceId, options, new UnstampedSink(sink), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception,
                "Plugin instance {InstanceId} failed to open a WebRTC session for {SourceId}.",
                pluginInstanceId, deviceSourceId);
            return CameraWebRtcOpening.Refused(
                CameraEndReason.Unknown, "The camera did not answer the request to negotiate");
        }
    }
}

internal sealed class UnstampedSink(ICameraSignalSink inner) : ICameraSignalSink
{
    public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
        inner.RaiseAsync(signal.Via is null ? signal : signal with { Via = null }, cancellationToken);
}

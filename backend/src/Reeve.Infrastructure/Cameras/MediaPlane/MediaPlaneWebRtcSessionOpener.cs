using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneWebRtcSessionOpener(
    ICameraWebRtcSessionOpener inner,
    MediaPlaneCameraPaths paths,
    MediaPlaneWhepClient whep,
    MediaPlaneIngestSessions held,
    MediaPlaneSwitches switches,
    IViewerNegotiationRecorder recorder,
    ISystemClock clock,
    ILogger<MediaPlaneWebRtcSessionOpener> logger) : ICameraWebRtcSessionOpener
{
    public async Task<bool> CanNegotiateAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (!(await switches.CurrentAsync(cancellationToken).ConfigureAwait(false)).WebRtc)
        {
            return await inner.CanNegotiateAsync(pluginInstanceId, deviceSourceId, cancellationToken)
                .ConfigureAwait(false);
        }

        var ingest = await paths.DeclaredAsync(pluginInstanceId, deviceSourceId, cancellationToken)
            .ConfigureAwait(false);
        if (ingest.Declared is not null)
        {
            return true;
        }

        if (await paths.HeldElsewhereAsync(
                ingest, MediaPlanePathNames.For(pluginInstanceId, deviceSourceId), cancellationToken)
            .ConfigureAwait(false))
        {
            return true;
        }

        return await inner.CanNegotiateAsync(pluginInstanceId, deviceSourceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CameraWebRtcOpening> OpenAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CameraWebRtcSessionOptions options_,
        ICameraSignalSink sink,
        CancellationToken cancellationToken)
    {
        if (!(await switches.CurrentAsync(cancellationToken).ConfigureAwait(false)).WebRtc)
        {
            return await inner.OpenAsync(pluginInstanceId, deviceSourceId, options_, sink, cancellationToken)
                .ConfigureAwait(false);
        }

        var ingest = await paths.DeclaredAsync(pluginInstanceId, deviceSourceId, cancellationToken)
            .ConfigureAwait(false);
        var name = MediaPlanePathNames.For(pluginInstanceId, deviceSourceId);
        if (ingest.Declared is null)
        {
            return await paths.HeldElsewhereForReadingAsync(ingest, name, cancellationToken).ConfigureAwait(false)
                ? CameraWebRtcOpening.Open(
                    PlaneSession(name, sink, pluginInstanceId, deviceSourceId, options_))
                : await inner.OpenAsync(pluginInstanceId, deviceSourceId, options_, sink, cancellationToken)
                    .ConfigureAwait(false);
        }

        var path = await paths.EnsureAsync(pluginInstanceId, deviceSourceId, ingest.Declared, cancellationToken)
            .ConfigureAwait(false);
        if (path is null)
        {
            return await inner.OpenAsync(pluginInstanceId, deviceSourceId, options_, sink, cancellationToken)
                .ConfigureAwait(false);
        }

        return CameraWebRtcOpening.Open(PlaneSession(path, sink, pluginInstanceId, deviceSourceId, options_));
    }

    private MediaPlaneWebRtcSession PlaneSession(
        string path,
        ICameraSignalSink sink,
        Guid pluginInstanceId,
        string deviceSourceId,
        CameraWebRtcSessionOptions options_) =>
        new(path, whep, sink, logger,
            probeCt => held.Holds(pluginInstanceId, deviceSourceId)
                ? Task.FromResult(false)
                : inner.CanNegotiateAsync(pluginInstanceId, deviceSourceId, probeCt),
            fallbackCt => inner.OpenAsync(pluginInstanceId, deviceSourceId, options_, sink, fallbackCt),
            recorder,
            clock);
}

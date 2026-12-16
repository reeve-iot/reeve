using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneCameraMediaOriginResolver(
    ICameraMediaOriginResolver inner,
    MediaPlaneCameraPaths paths,
    Go2RtcRemuxClient remux,
    MediaPlaneCameraCodecs codecs,
    IMediaPlaneSettings mediaPlane,
    MediaPlaneSwitches switches,
    ILogger<MediaPlaneCameraMediaOriginResolver> logger) : ICameraMediaOriginResolver
{
    public async Task<CameraMediaOrigin?> ResolveAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        var served = await PlaneOriginAsync(pluginInstanceId, deviceSourceId, cancellationToken)
            .ConfigureAwait(false);
        return served
            ?? await inner.ResolveAsync(pluginInstanceId, deviceSourceId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CameraMediaOrigin?> PlaneOriginAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        var configured = mediaPlane.Current;
        var enabled = await switches.CurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!configured.IsRemuxConfigured || !enabled.Fmp4)
        {
            return null;
        }

        var ingest = await paths.DeclaredAsync(pluginInstanceId, deviceSourceId, cancellationToken)
            .ConfigureAwait(false);
        var name = MediaPlanePathNames.For(pluginInstanceId, deviceSourceId);

        string? path;
        if (ingest.Declared is null)
        {
            path = await paths.HeldElsewhereForReadingAsync(ingest, name, cancellationToken).ConfigureAwait(false)
                ? name
                : null;
        }
        else
        {
            path = await paths.EnsureAsync(pluginInstanceId, deviceSourceId, ingest.Declared, cancellationToken)
                .ConfigureAwait(false);
        }

        if (path is null)
        {
            return null;
        }

        var plane = new Uri(configured.RtspAddress!, path);
        var codec = codecs.Reconcile(
            path, await paths.PublishedVideoCodecAsync(path, cancellationToken).ConfigureAwait(false));
        var source = !enabled.ForceTranscode && Playable(codec)
            ? plane.AbsoluteUri
            : enabled.Transcoding ? ReEncoded(plane, configured.EncoderHardware) : null;
        if (source is null)
        {
            LogTranscodingOff(logger, deviceSourceId);
            return null;
        }

        if (!await remux.EnsureStreamAsync(path, source, cancellationToken).ConfigureAwait(false))
        {
            logger.LogWarning("The remux would not serve {SourceId}; it keeps the transports it had.", deviceSourceId);
            return null;
        }

        var reference = Uri.EscapeDataString(path);
        return new CameraMediaOrigin(
            configured.RemuxAddress!,
            SnapshotPath: $"/api/frame.jpeg?src={reference}",
            MseStreamPath: $"/api/stream.mp4?src={reference}",
            Headers: configured.AuthenticationHeader() is { } authorization
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = authorization.ToString() }
                : null);
    }

    private static bool Playable(string? codec) =>
        codec is null || codec.Equals("H264", StringComparison.OrdinalIgnoreCase);

    private static string ReEncoded(Uri plane, string? hardware) =>
        $"ffmpeg:{plane.AbsoluteUri}#video=h264"
        + (string.IsNullOrWhiteSpace(hardware) ? string.Empty : $"#hardware={hardware.Trim()}");

    [LoggerMessage(Level = LogLevel.Information, Message = "Transcoding is switched off; {SourceId} keeps the transports it had.")]
    private static partial void LogTranscodingOff(ILogger logger, string sourceId);
}

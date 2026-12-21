using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneCameraPaths(
    IPluginInstanceManager pluginInstanceManager,
    MediaMtxControlClient control,
    IMediaPlaneSettings mediaPlane,
    MediaPlaneIngestPeers peers,
    ILogger<MediaPlaneCameraPaths> logger)
{
    public readonly record struct PlaneIngest(CameraPlaneIngest? Declared, bool MayBeHeldElsewhere);

    public async Task<PlaneIngest> DeclaredAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        if (!mediaPlane.Current.IsConfigured
            || PluginCapabilities.Of<ICameraPlaneIngestSource>(pluginInstanceManager.GetPlugin(pluginInstanceId)) is not { } declaring)
        {
            return new PlaneIngest(null, false);
        }

        try
        {
            var declared = await declaring.GetPlaneIngestAsync(deviceSourceId, cancellationToken).ConfigureAwait(false);
            if (declared is null)
            {
                return new PlaneIngest(null, true);
            }

            return IsPullable(declared) ? new PlaneIngest(declared, false) : new PlaneIngest(null, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Plugin instance {InstanceId} failed to declare a plane ingest for {SourceId}.",
                pluginInstanceId, deviceSourceId);
            return new PlaneIngest(null, false);
        }
    }

    public async Task<bool> HeldElsewhereAsync(
        PlaneIngest ingest,
        string path,
        CancellationToken cancellationToken) =>
        ingest.MayBeHeldElsewhere
        && await control.HoldsPathAsync(path, cancellationToken).ConfigureAwait(false);

    public async Task<bool> HeldElsewhereForReadingAsync(
        PlaneIngest ingest,
        string path,
        CancellationToken cancellationToken) =>
        ingest.MayBeHeldElsewhere
        && await control.HoldsReadyPathAsync(path, cancellationToken).ConfigureAwait(false);

    public Task<string?> PublishedVideoCodecAsync(string path, CancellationToken cancellationToken) =>
        control.PublishedVideoCodecAsync(path, cancellationToken);

    public async Task<string?> EnsureAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CameraPlaneIngest declared,
        CancellationToken cancellationToken)
    {
        var path = MediaPlanePathNames.For(pluginInstanceId, deviceSourceId);
        var source = SourceFor(declared, path, pluginInstanceId, deviceSourceId);
        if (source is null
            || !await control.EnsurePathAsync(path, source, PeerSourcesFor(declared, path, pluginInstanceId, deviceSourceId), cancellationToken).ConfigureAwait(false))
        {
            LogMediaPlaneDeclinedSource(logger, deviceSourceId);
            return null;
        }

        return path;
    }

    private MediaPlaneSource? SourceFor(
        CameraPlaneIngest declared,
        string path,
        Guid pluginInstanceId,
        string deviceSourceId)
    {
        if (declared.Kind == CameraPlaneIngestKind.Pull)
        {
            return new MediaPlaneSource(declared.Address!, declared.Username, declared.Password)
            {
                HeldOpen = true,
            };
        }

        var credential = MediaPlaneIngestCredential.For(mediaPlane.Current);
        if (credential is null || mediaPlane.Current.IngestAddress is null)
        {
            logger.LogWarning(
                "The media plane cannot pull {SourceId} from this backend: no ingest address is configured.",
                deviceSourceId);
            return null;
        }

        if (PullScheme(mediaPlane.Current.IngestAddress.Scheme) is null)
        {
            logger.LogWarning(
                "The media plane cannot pull {SourceId} over {Scheme}; this backend serves ingest on http or https.",
                deviceSourceId, mediaPlane.Current.IngestAddress.Scheme);
            return null;
        }

        return IngestSource(mediaPlane.Current.IngestAddress, credential, path, pluginInstanceId, deviceSourceId);
    }

    private MediaPlanePeerSources PeerSourcesFor(
        CameraPlaneIngest declared,
        string path,
        Guid pluginInstanceId,
        string deviceSourceId)
    {
        if (declared.Kind != CameraPlaneIngestKind.HostNegotiated
            || MediaPlaneIngestCredential.For(mediaPlane.Current) is not { } credential)
        {
            return MediaMtxControlClient.NoPeers;
        }

        return async cancellationToken =>
            (await peers.RunningIngestAddressesAsync(cancellationToken).ConfigureAwait(false))
            .Select(address => IngestSource(address, credential, path, pluginInstanceId, deviceSourceId))
            .OfType<MediaPlaneSource>()
            .ToArray();
    }

    private static MediaPlaneSource? IngestSource(
        Uri ingestAddress,
        MediaPlaneIngestCredential credential,
        string path,
        Guid pluginInstanceId,
        string deviceSourceId)
    {
        if (PullScheme(ingestAddress.Scheme) is not { } scheme)
        {
            return null;
        }

        var ingest = new UriBuilder(ingestAddress)
        {
            Scheme = scheme,
            Path = MediaPlaneIngestRoute.For(pluginInstanceId, deviceSourceId),
        };

        return new MediaPlaneSource(ingest.Uri, path, credential.PasswordFor(path));
    }

    private static string? PullScheme(string ingestScheme) => ingestScheme switch
    {
        "http" => "whep",
        "https" => "wheps",
        _ => null,
    };

    private static bool IsPullable(CameraPlaneIngest declared) =>
        declared.Kind == CameraPlaneIngestKind.HostNegotiated
        || (declared.Address is { Scheme: "rtsp" or "rtsps" } address && !string.IsNullOrEmpty(address.Host));

    public static bool IsPullScheme(string? sourceScheme) => sourceScheme is "rtsp" or "rtsps";

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane would not take {SourceId}; falling through to the plugin.")]
    private static partial void LogMediaPlaneDeclinedSource(ILogger logger, string sourceId);
}

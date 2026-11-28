using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Cameras;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneAdministrationService(
    IAuthorizationService authorization,
    MediaMtxControlClient control,
    Go2RtcRemuxClient remux,
    MediaPlaneHardwareProbeCache hardware,
    MediaPlaneIngestSessions ingestSessions,
    MediaPlaneSwitches switches,
    IAuditWriter audit,
    ReeveDbContext dbContext,
    IViewerNegotiationStore negotiations,
    IOptions<CameraMediaPlaneOptions> options,
    ISystemClock clock) : IMediaPlaneAdministrationService
{
    private static readonly TimeSpan NoOffLanAddressWindow = TimeSpan.FromMinutes(15);

    public async Task<MediaPlaneStatusResponse> GetStatusAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        await EnsureMayViewAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        var settings = options.Value;

        var sessionsRead = settings.IsConfigured
            ? control.WebRtcSessionCountAsync(cancellationToken)
            : Task.FromResult<int?>(null);
        var registeredRead = settings.IsConfigured
            ? control.RegisteredPathsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<MediaMtxRegisteredPath>>([]);
        var readersRead = settings.IsConfigured
            ? control.RtspReaderCountAsync(cancellationToken)
            : Task.FromResult<int?>(null);

        var probeRead = ProbeAsync(settings, refresh: false, cancellationToken);
        var streamsRead = settings.IsRemuxConfigured
            ? remux.StreamsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<Go2RtcStream>>([]);
        var switchesRead = SwitchesAsync(cancellationToken);
        var viewerIceRead = ViewerIceAsync(settings, cancellationToken);

        await Task.WhenAll(sessionsRead, registeredRead, readersRead, probeRead, streamsRead, switchesRead, viewerIceRead)
            .ConfigureAwait(false);

        var sessions = await sessionsRead.ConfigureAwait(false);
        var registered = (await registeredRead.ConfigureAwait(false)).Count;
        var readers = await readersRead.ConfigureAwait(false);
        var probe = (await probeRead.ConfigureAwait(false)).Entries;
        var transcoded = (await streamsRead.ConfigureAwait(false)).Count(stream => stream.Transcoded);

        return new MediaPlaneStatusResponse(
            new MediaPlaneDeployment(
                settings.IsConfigured, settings.IsRemuxConfigured, settings.ServesIngest, MissingSettings(settings)),
            sessions is not null,
            probe is not null,
            await switchesRead.ConfigureAwait(false),
            new MediaPlaneAggregates(
                registered,
                sessions ?? 0,
                readers ?? 0,
                transcoded,
                ingestSessions.Count,
                settings.IngestCapacity),
            new MediaPlaneTimeouts(
                settings.PlaneReadTimeout.TotalSeconds,
                settings.IngestBudget.TotalSeconds,
                settings.WhepWait.TotalSeconds),
            settings.EncoderHardware,
            await viewerIceRead.ConfigureAwait(false));
    }

    public async Task<MediaPlaneViewerStatsResponse> GetViewerStatsAsync(
        Guid actorUserId, string window, CancellationToken cancellationToken)
    {
        await EnsureMayViewAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        if (!MediaPlaneViewerStatsWindows.TryResolve(window, out var span))
        {
            throw new ArgumentOutOfRangeException(nameof(window), window, "Unknown statistics window.");
        }

        return await negotiations.ReadStatsAsync(window, clock.UtcNow - span, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaPlaneViewerIceStatus?> ViewerIceAsync(
        CameraMediaPlaneOptions settings, CancellationToken cancellationToken)
    {
        if (!ViewerStunUrl.IsOn(settings))
        {
            return null;
        }

        var since = clock.UtcNow - NoOffLanAddressWindow;
        return new MediaPlaneViewerIceStatus(
            await negotiations.PlaneHasNoOffLanAddressAsync(since, cancellationToken).ConfigureAwait(false));
    }

    public async Task<MediaPlaneCamerasResponse> GetCamerasAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        await EnsureMayViewAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        if (!options.Value.IsConfigured)
        {
            return new MediaPlaneCamerasResponse([], []);
        }

        var live = await control.LivePathsAsync(cancellationToken).ConfigureAwait(false);
        if (live.Count == 0)
        {
            return new MediaPlaneCamerasResponse([], []);
        }

        var directory = MediaPlanePathDirectory.Of(await CamerasAsync(cancellationToken).ConfigureAwait(false));
        var streams = new Dictionary<string, Go2RtcStream>(StringComparer.Ordinal);
        foreach (var stream in await remux.StreamsAsync(cancellationToken).ConfigureAwait(false))
        {
            streams[stream.Name] = stream;
        }

        var rows = new List<MediaPlaneCameraRow>();
        var orphans = new List<string>();
        foreach (var path in live)
        {
            if (directory.Find(path.Name) is not { } camera)
            {
                orphans.Add(path.Name);
                continue;
            }

            var stream = streams.GetValueOrDefault(path.Name);
            rows.Add(new MediaPlaneCameraRow(
                path.Name,
                camera.DeviceId,
                camera.DeviceName,
                path.VideoCodec,
                path.Ready,
                path.ReadySince,
                path.Readers,
                path.BytesReceived,
                path.BytesSent,
                stream?.Transcoded ?? false,
                stream?.Hardware));
        }

        return new MediaPlaneCamerasResponse(rows, orphans);
    }

    public async Task<MediaPlaneHardwareResponse> GetHardwareAsync(
        Guid actorUserId, bool refresh, CancellationToken cancellationToken)
    {
        await EnsureMayViewAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        var settings = options.Value;
        var probe = await ProbeAsync(settings, refresh, cancellationToken).ConfigureAwait(false);

        return new MediaPlaneHardwareResponse(
            settings.EncoderHardware, probe.Entries is not null, probe.ProbedAtUtc, probe.Entries ?? []);
    }

    public async Task<MediaPlaneStatusResponse> UpdateSwitchesAsync(
        Guid actorUserId, UpdateMediaPlaneSwitchesRequest request, CancellationToken cancellationToken)
    {
        await EnsureMayViewAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        await authorization
            .EnsurePermissionAsync(actorUserId, PermissionCodes.CamerasMediaManage, cancellationToken)
            .ConfigureAwait(false);

        await switches.SaveAsync(request, cancellationToken).ConfigureAwait(false);

        await audit.WriteAsync(
            new AuditEntry(
                ActorUserId: actorUserId,
                Action: "cameras.media-plane.switches-changed",
                EntityType: "cameras",
                Metadata: new
                {
                    webRtcEnabled = request.WebRtcEnabled,
                    fmp4Enabled = request.Fmp4Enabled,
                    transcodingEnabled = request.TranscodingEnabled,
                }),
            cancellationToken)
            .ConfigureAwait(false);

        return await GetStatusAsync(actorUserId, cancellationToken).ConfigureAwait(false);
    }

    private Task<(IReadOnlyList<MediaPlaneHardwareProbeEntry>? Entries, DateTimeOffset ProbedAtUtc)> ProbeAsync(
        CameraMediaPlaneOptions settings, bool refresh, CancellationToken cancellationToken) =>
        settings.IsRemuxConfigured
            ? hardware.GetAsync(refresh, remux.HardwareAsync, cancellationToken)
            : Task.FromResult<(IReadOnlyList<MediaPlaneHardwareProbeEntry>? Entries, DateTimeOffset ProbedAtUtc)>(
                (null, clock.UtcNow));

    private Task EnsureMayViewAsync(Guid actorUserId, CancellationToken cancellationToken) =>
        authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.CamerasMediaView, cancellationToken);

    private async Task<IReadOnlyList<MediaPlaneCameraIdentity>> CamerasAsync(CancellationToken cancellationToken)
    {
        var sources = await dbContext.LogicalDevices
            .AsNoTracking()
            .SelectMany(
                device => device.Sources,
                (device, source) => new
                {
                    DeviceId = device.Id,
                    device.FriendlyName,
                    source.PluginInstanceId,
                    source.ExternalId,
                })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return
        [
            .. sources
                .Where(source => !string.IsNullOrWhiteSpace(source.ExternalId))
                .Select(source => new MediaPlaneCameraIdentity(
                    source.DeviceId, source.PluginInstanceId, source.ExternalId, source.FriendlyName)),
        ];
    }

    private static IReadOnlyList<string> MissingSettings(CameraMediaPlaneOptions settings)
    {
        var missing = new List<string>();

        if (!settings.Enabled)
        {
            missing.Add(Key(nameof(settings.Enabled)));
        }

        if (settings.ControlAddress is null)
        {
            missing.Add(Key(nameof(settings.ControlAddress)));
        }

        if (settings.SignallingAddress is null)
        {
            missing.Add(Key(nameof(settings.SignallingAddress)));
        }

        if (string.IsNullOrEmpty(settings.Username))
        {
            missing.Add(Key(nameof(settings.Username)));
        }

        if (!settings.IsConfigured)
        {
            return missing;
        }

        if (settings.RemuxAddress is not { IsAbsoluteUri: true })
        {
            missing.Add(Key(nameof(settings.RemuxAddress)));
        }

        if (settings.RtspAddress is not { IsAbsoluteUri: true, UserInfo: "" })
        {
            missing.Add(Key(nameof(settings.RtspAddress)));
        }

        if (settings.IngestAddress is null)
        {
            missing.Add(Key(nameof(settings.IngestAddress)));
        }

        if (string.IsNullOrEmpty(settings.IngestSecret))
        {
            missing.Add(Key(nameof(settings.IngestSecret)));
        }

        return missing;
    }

    private async Task<MediaPlaneSwitchSet> SwitchesAsync(CancellationToken cancellationToken)
    {
        const string NoPlane = "The media plane is not configured.";
        const string NoRemux = "The remux is not configured.";
        const string TranscodingOff = "Re-encoding is switched off.";

        var declared = await switches.DeclaredAsync(cancellationToken).ConfigureAwait(false);
        var effective = await switches.CurrentAsync(cancellationToken).ConfigureAwait(false);

        return new MediaPlaneSwitchSet(
            State(declared.WebRtc, effective.WebRtc, NoPlane),
            State(declared.Fmp4, effective.Fmp4, NoRemux),
            State(declared.Transcoding, effective.Transcoding, NoRemux),
            State(
                declared.ForceTranscode,
                effective.ForceTranscode,
                declared.Transcoding ? NoRemux : TranscodingOff));
    }

    private static MediaPlaneSwitchState State(bool declared, bool effective, string reason) =>
        new(declared, effective, declared && !effective ? reason : null);

    private static string Key(string name) => $"{CameraMediaPlaneOptions.SectionName}:{name}";
}

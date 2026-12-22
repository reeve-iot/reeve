using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record StoredMediaPlaneSwitches(bool WebRtc, bool Fmp4, bool Transcoding, bool ForceTranscode = false);

public sealed record MediaPlaneEffectiveSwitches(bool WebRtc, bool Fmp4, bool Transcoding, bool ForceTranscode);

public sealed class MediaPlaneSwitches(
    IServiceScopeFactory scopeFactory,
    IMediaPlaneSettings mediaPlane,
    ISystemClock clock,
    IFeatureConfig<StoredMediaPlaneSwitches> feature)
{
    public const string SettingsKey = "mediaPlane";
    public const string SettingName = "switches";

    public Task<StoredMediaPlaneSwitches> DeclaredAsync(CancellationToken cancellationToken) =>
        Task.FromResult(feature.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.MediaPlane)));

    public async Task<MediaPlaneEffectiveSwitches> CurrentAsync(CancellationToken cancellationToken)
    {
        var configured = mediaPlane.Current;
        if (!configured.IsConfigured) return new MediaPlaneEffectiveSwitches(false, false, false, false);
        var declared = await DeclaredAsync(cancellationToken).ConfigureAwait(false);
        var transcoding = declared.Transcoding && configured.IsRemuxConfigured;
        return new MediaPlaneEffectiveSwitches(
            declared.WebRtc && configured.IsConfigured,
            declared.Fmp4 && configured.IsRemuxConfigured,
            transcoding,
            declared.ForceTranscode && transcoding);
    }

    public async Task SaveAsync(UpdateMediaPlaneSwitchesRequest request, CancellationToken cancellationToken)
    {
        feature.EnsureWritable();
        var asked = new StoredMediaPlaneSwitches(request.WebRtcEnabled, request.Fmp4Enabled,
            request.TranscodingEnabled, request.ForceTranscodeEnabled);
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntegrationSettingsStore>();
        await scope.ServiceProvider.GetRequiredService<IConfigChangeWriter>()
            .WriteAsync([new ChangeEntry("media_plane")],
                () => store.SaveValueAsync(SettingsKey, SettingName, asked, clock.UtcNow, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }
}

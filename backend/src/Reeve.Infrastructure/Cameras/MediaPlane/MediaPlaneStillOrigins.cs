using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneStillOrigins(
    IPluginInstanceManager plugins,
    IMediaPlaneSettings mediaPlane,
    MediaPlaneSwitches switches,
    TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(Guid PluginInstanceId, string DeviceSourceId), Ready> ready = new();

    public async Task<CameraMediaOrigin?> ResolveAsync(
        ICameraMediaOriginResolver origins,
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken)
    {
        var camera = (pluginInstanceId, deviceSourceId);
        var basis = new Basis(
            plugins.GetPlugin(pluginInstanceId),
            mediaPlane.Current,
            await switches.CurrentAsync(cancellationToken).ConfigureAwait(false));
        if (ready.TryGetValue(camera, out var held)
            && held.Basis == basis
            && clock.GetElapsedTime(held.ResolvedAt) < Lifetime)
        {
            return held.Origin;
        }

        var origin = await origins.ResolveAsync(pluginInstanceId, deviceSourceId, cancellationToken).ConfigureAwait(false);
        if (origin is not null && basis.Plane.IsRemuxConfigured && origin.BaseUri == basis.Plane.RemuxAddress)
        {
            ready[camera] = new Ready(origin, basis, clock.GetTimestamp());
        }

        return origin;
    }

    public void Forget(Guid pluginInstanceId, string deviceSourceId, CameraMediaOrigin origin)
    {
        var camera = (pluginInstanceId, deviceSourceId);
        if (ready.TryGetValue(camera, out var held) && ReferenceEquals(held.Origin, origin))
        {
            ready.TryRemove(KeyValuePair.Create(camera, held));
        }
    }

    private sealed record Basis(IReevePlugin? Plugin, MediaPlaneSettings Plane, MediaPlaneEffectiveSwitches Switches);

    private sealed record Ready(CameraMediaOrigin Origin, Basis Basis, long ResolvedAt);
}

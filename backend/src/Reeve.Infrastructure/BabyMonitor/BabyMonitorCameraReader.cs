using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorCameraRoute(Guid PluginInstanceId, string ExternalId);

public sealed record BabyMonitorCameraReading(bool Available, bool OperatorStopped, BabyMonitorCameraRoute? Route)
{
    public static BabyMonitorCameraReading Gone { get; } = new(false, false, null);
}

public interface IBabyMonitorCameraReader
{
    Task<BabyMonitorCameraReading> ReadAsync(Guid cameraId, CancellationToken ct);
}

public sealed class BabyMonitorCameraReader(
    IConfigView<DeviceState> devices, IConfigView<PluginConfig> plugins, DeviceIngestViewCache views) : IBabyMonitorCameraReader
{
    public async Task<BabyMonitorCameraReading> ReadAsync(Guid cameraId, CancellationToken ct)
    {
        var instances = plugins.Current.Instances;
        if (!devices.Current.TryGetRecord(cameraId, out var device) || device.RetiredAtUtc is not null
            || await views.GetAsync(cameraId, ct) is not { } view)
        {
            return BabyMonitorCameraReading.Gone;
        }

        var route = view.ActiveSource is { } active
            ? new BabyMonitorCameraRoute(device.Sources.Single(source => source.Id == active.Id).PluginInstanceId, active.ExternalId)
            : null;
        var running = route is null
            ? device.Sources.Any(source => instances.KeyState(source.PluginInstanceId).IsEnabled)
            : instances.KeyState(route.PluginInstanceId).IsEnabled;
        return new BabyMonitorCameraReading(view.Availability == DeviceAvailability.Online, !running, route);
    }
}

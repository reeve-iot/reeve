using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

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

public sealed class BabyMonitorCameraReader(IServiceScopeFactory scopes) : IBabyMonitorCameraReader
{
    public async Task<BabyMonitorCameraReading> ReadAsync(Guid cameraId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.AsNoTracking().Include(d => d.Sources)
            .SingleOrDefaultAsync(d => d.Id == cameraId && d.RetiredAtUtc == null, ct);
        if (device is null)
        {
            return BabyMonitorCameraReading.Gone;
        }

        var active = device.Sources.SingleOrDefault(s => s.Id == device.ActiveSourceId);
        var instanceIds = (active is null ? device.Sources : [active]).Select(s => s.PluginInstanceId).Distinct().ToArray();
        var running = await db.PluginInstances.AsNoTracking().AnyAsync(p => instanceIds.Contains(p.Id) && p.IsEnabled, ct);
        return new BabyMonitorCameraReading(
            device.Availability == DeviceAvailability.Online,
            !running,
            active is null ? null : new BabyMonitorCameraRoute(active.PluginInstanceId, active.ExternalId));
    }
}

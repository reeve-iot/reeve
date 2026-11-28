using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class InfrastructurePluginDeviceMetadata(
    Guid instanceId,
    PluginDeviceTypeScope deviceTypes,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IServiceScopeFactory serviceScopeFactory,
    bool hostView) : IPluginDeviceMetadata
{
    private JsonDocument? ViewOf(JsonDocument? stored) => hostView ? stored : DeviceExposureMetadataKeys.ForPluginRead(stored);

    private bool IsVisible(Guid logicalDeviceId) =>
        PluginDeviceVisibility.IsVisible(
            instanceId, deviceTypes, ownershipIndex, logicalDeviceId, PluginDeviceVisibility.ResolveStoredType(ownershipIndex, logicalDeviceId));

    private void EnsureVisible(Guid logicalDeviceId)
    {
        if (!IsVisible(logicalDeviceId))
            throw new PluginPermissionDeniedException(PluginPermissions.DevicesRead);
    }

    private void EnsureOwner(Guid logicalDeviceId)
    {
        EnsureVisible(logicalDeviceId);
        if (!ownershipIndex.TryGetByLogicalId(logicalDeviceId, out var owned) || owned.PluginInstanceId != instanceId)
            throw new PluginPermissionDeniedException(PluginPermissions.DevicesControl, "device metadata is written only by the plugin instance that owns the device");
    }

    public async Task<JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct)
    {
        if (!IsVisible(logicalDeviceId))
            return null;

        using var scope = serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.DeviceCloudExposures.AsNoTracking()
            .FirstOrDefaultAsync(m => m.LogicalDeviceId == logicalDeviceId, ct);
        return ViewOf(row?.MetadataJson);
    }

    public async Task SetAsync(Guid logicalDeviceId, JsonDocument? metadata, CancellationToken ct)
    {
        EnsureOwner(logicalDeviceId);
        using var scope = serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        await EnsurePluginInstanceAsync(db, ct);

        var store = scope.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>();
        await store.ReplacePluginKeysAsync(logicalDeviceId, instanceId, DeviceExposureMetadataKeys.ForPluginWrite(metadata), now, ct);
    }

    private async Task EnsurePluginInstanceAsync(ReeveDbContext db, CancellationToken ct)
    {
        if (!await db.PluginInstances.AnyAsync(instance => instance.Id == instanceId, ct))
        {
            throw new InvalidOperationException(
                "Device metadata is written by a plugin instance; this trigger or workflow block runs without one, so nothing was stored.");
        }
    }

    public async Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct)
    {
        EnsureOwner(logicalDeviceId);
        using var scope = serviceScopeFactory.CreateScope();
        await EnsurePluginInstanceAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), ct);
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var store = scope.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>();
        await store.ClearPluginKeysAsync(logicalDeviceId, now, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, JsonDocument?>> GetAllAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.DeviceCloudExposures.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

        return rows.Where(m => IsVisible(m.LogicalDeviceId)).ToDictionary(m => m.LogicalDeviceId, m => ViewOf(m.MetadataJson));
    }
}

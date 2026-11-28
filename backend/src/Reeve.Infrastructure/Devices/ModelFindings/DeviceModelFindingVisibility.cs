using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class DeviceModelFindingVisibility(ReeveDbContext db, WorkflowDbContext workflowDb,
    IAuthorizationService authorizationService) : IDeviceModelFindingVisibility
{
    public async Task<bool> CanSeeObjectAsync(Guid userId, string objectType, Guid objectId, CancellationToken cancellationToken) => objectType switch
    {
        "device" => await db.LogicalDevices.AsNoTracking().Where(device => device.Id == objectId)
            .Where(await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken)).AnyAsync(cancellationToken),
        "automation" => await db.Automations.AsNoTracking().AnyAsync(item => item.Id == objectId && item.CreatedByUserId == userId, cancellationToken),
        "scene" => await db.Scenes.AsNoTracking().AnyAsync(item => item.Id == objectId, cancellationToken)
            && await authorizationService.CanAccessSceneAsync(userId, objectId, cancellationToken),
        "workflow" => await workflowDb.Workflows.AsNoTracking().AnyAsync(item => item.Id == objectId && item.CreatedByUserId == userId, cancellationToken),
        "babymonitor" => await db.BabyMonitorProfiles.AsNoTracking().AnyAsync(item => item.Id == objectId, cancellationToken)
            && (await authorizationService.GetPermissionCodesAsync(userId, cancellationToken)).Contains(PermissionCodes.BabyMonitorManage),
        "utility-meter" => await db.UtilityMeters.AsNoTracking().AnyAsync(item => item.Id == objectId, cancellationToken)
            && (await authorizationService.GetPermissionCodesAsync(userId, cancellationToken)).Contains(PermissionCodes.UtilityView),
        _ => false,
    };

    public async Task<IReadOnlySet<Guid>> FilterVisibleDevicesAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0) return new HashSet<Guid>();
        var filter = await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken);
        return (await db.LogicalDevices.AsNoTracking().Where(filter).Where(device => deviceIds.Contains(device.Id))
            .Select(device => device.Id).ToListAsync(cancellationToken)).ToHashSet();
    }
}

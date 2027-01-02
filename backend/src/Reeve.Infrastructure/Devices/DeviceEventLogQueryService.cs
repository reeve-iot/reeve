using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public sealed class DeviceEventLogQueryService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService,
    ICurrentUserAccessor currentUserAccessor,
    ReeveReadDbContext? readDbContext = null) : IDeviceEventLogQueryService
{
    private const int MaxLimit = 500;
    private const int DefaultLimit = 100;

    private readonly DbContext readContext = (DbContext?)readDbContext ?? dbContext;
    private readonly IAuthorizationService authorizationService = authorizationService;

    public async Task<IReadOnlyCollection<DeviceEventLogResponse>> GetRecentEventsAsync(
        Guid userId,
        Guid? deviceId = null,
        int limit = DefaultLimit,
        RotationFilter? rotations = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveLimit = limit <= 0 ? DefaultLimit : Math.Min(limit, MaxLimit);

        var accessibleFilter = await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken);
        var devices = dbContext.Set<LogicalDevice>().AsNoTracking().Where(accessibleFilter);
        if (deviceId is { } asked)
        {
            devices = devices.Where(d => d.Id == asked);
        }
        var accessibleDeviceIds = (await devices
            .Select(d => d.Id)
            .ToListAsync(cancellationToken)).ToHashSet();
        if (currentUserAccessor.Principal is { } principal)
        {
            accessibleDeviceIds.IntersectWith(
                await authorizationService.FilterDevicesWithinPatScopeAsync(principal, accessibleDeviceIds, cancellationToken));
        }

        var query = readContext.Set<DeviceEventLog>().AsNoTracking()
            .Where(e => accessibleDeviceIds.Contains(e.LogicalDeviceId));
        query = rotations switch
        {
            null => query,
            RotationFilter.Exclude => query.Where(e => e.EventType != DeviceEventTypeTokens.DialRotated),
            RotationFilter.LatestPerButton => query
                .Where(e => e.EventType == DeviceEventTypeTokens.DialRotated)
                .GroupBy(e => new { e.LogicalDeviceId, e.ButtonIndex })
                .Select(g => g.OrderByDescending(e => e.OccurredAtUtc).ThenByDescending(e => e.Id).First()),
            _ => throw new ArgumentOutOfRangeException(nameof(rotations), rotations, null),
        };

        var rows = await query
            .OrderByDescending(e => e.OccurredAtUtc)
            .ThenByDescending(e => e.Id)
            .Take(effectiveLimit)
            .Select(e => new DeviceEventLogResponse(
                e.Id,
                e.LogicalDeviceId,
                e.EventType,
                e.ButtonIndex,
                e.ClickCount,
                e.SceneId,
                e.RawJson,
                e.OccurredAtUtc,
                e.ObjectClass,
                e.Zone,
                e.Confidence,
                e.ChimeSound)
            {
                EventId = e.EventId,
                Plate = e.Plate,
                PlateScore = e.PlateScore,
                SoundClass = e.SoundClass,
                Steps = e.Steps,
            })
            .ToListAsync(cancellationToken);

        return rows;
    }
}

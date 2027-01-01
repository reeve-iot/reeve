using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.CommandLog;

internal static class StoredCommandLogs
{
    public static async Task<List<DeviceCommandLog>> NewestAsync(
        ReeveDbContext database, Guid[] deviceIds, CancellationToken cancellationToken) =>
        deviceIds.Length == 0
            ? []
            : await database.LogicalDevices
                .AsNoTracking()
                .Where(device => deviceIds.Contains(device.Id))
                .SelectMany(device => database.DeviceCommandLogs
                    .Where(entry => entry.LogicalDeviceId == device.Id)
                    .OrderByDescending(entry => entry.CreatedAtUtc)
                    .ThenBy(entry => device.Id)
                    .Take(CommandLogResponses.Shown))
                .ToListAsync(cancellationToken);
}

using Microsoft.EntityFrameworkCore;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Users;

internal sealed class PushDeviceService(ReeveDbContext dbContext) : IPushDeviceService
{
    public async Task<PushDeviceResponse> RegisterDeviceAsync(
        Guid userId,
        RegisterPushDeviceRequest request,
        CancellationToken cancellationToken = default)
    {
        var existingDevice = await dbContext.UserPushDevices
            .FirstOrDefaultAsync(d => d.UserId == userId && d.Token == request.Token, cancellationToken);

        UserPushDevice device;
        if (existingDevice is not null)
        {
            existingDevice.UpdateLastSeen(DateTimeOffset.UtcNow);
            dbContext.UserPushDevices.Update(existingDevice);
            device = existingDevice;
        }
        else
        {
            device = new UserPushDevice(Guid.NewGuid(), userId, request.Platform, request.Token, DateTimeOffset.UtcNow);
            dbContext.UserPushDevices.Add(device);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return new PushDeviceResponse
        {
            Id = device.Id,
            Platform = device.Platform,
            CreatedAt = device.CreatedAtUtc,
            LastSeenAt = device.LastSeenAtUtc
        };
    }

    public async Task<bool> UnregisterDeviceAsync(
        Guid userId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        var deleted = await dbContext.UserPushDevices
            .Where(d => d.Id == deviceId && d.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        return deleted > 0;
    }

    public async Task<IReadOnlyCollection<PushDeviceResponse>> GetUserDevicesAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var devices = await dbContext.UserPushDevices
            .Where(d => d.UserId == userId)
            .Select(d => new PushDeviceResponse
            {
                Id = d.Id,
                Platform = d.Platform,
                CreatedAt = d.CreatedAtUtc,
                LastSeenAt = d.LastSeenAtUtc
            })
            .ToListAsync(cancellationToken);

        return devices;
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.Motion;

internal interface IMotionCameraCheck
{
    Task<bool> ExistsAsync(Guid cameraId, CancellationToken cancellationToken);
}

internal sealed class DatabaseMotionCameraCheck(IServiceScopeFactory scopeFactory) : IMotionCameraCheck
{
    public async Task<bool> ExistsAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.LogicalDevices.AsNoTracking()
            .AnyAsync(
                device => device.Id == cameraId && device.DeviceType == DeviceTypes.Camera && device.RetiredAtUtc == null,
                cancellationToken)
            .ConfigureAwait(false);
    }
}

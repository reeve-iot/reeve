using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal static partial class IngestViewCaching
{
    static partial void AddLiveDeviceStates(IServiceCollection services) =>
        services.TryAddSingleton<ILiveDeviceStates>(provider => new SharedSiloDeviceStates(() =>
        {
            using var scope = provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Database.GetConnectionString()!;
        }));
}

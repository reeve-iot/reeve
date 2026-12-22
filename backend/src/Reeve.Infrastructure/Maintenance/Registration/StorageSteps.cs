using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class StorageSteps
{
    public static IServiceCollection AddStorageSteps(this IServiceCollection services, IConfiguration configuration) => services
        .AddMaintenanceStep<StorageSwitchStep>(StorageSwitchStep.Name, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class StorageSteps
{
    public static IServiceCollection AddStorageSteps(this IServiceCollection services, IConfiguration configuration) => services
        .AddMaintenanceStepOnRequest<StorageSwitchStep>(StorageSwitchStep.Name, Timeout.InfiniteTimeSpan);
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Onboarding;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class DeviceSteps
{
    public static IServiceCollection AddDeviceSteps(this IServiceCollection services, IConfiguration configuration) => services
        .AddMaintenanceStep<CommandCleanUpStep>("command-clean-up", TimeSpan.FromMinutes(1))
        .AddMaintenanceStep<OnboardingSessionsStep>("onboarding-sessions", TimeSpan.FromMinutes(1))
        .AddMaintenanceStep<OnboardingPurgeStep>("onboarding-purge", TimeSpan.FromDays(1))
        .AddMaintenanceStep<DeviceModelJobsStep>(DeviceModelJobsStep.Name, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan)
        .AddMaintenanceStep<DeviceRedescribeStep>(DeviceRedescribeStep.Name, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan)
        .AddMaintenanceStep<DeviceModelRetentionStep>("device-model-retention", TimeSpan.FromHours(1))
        .AddMaintenanceStep<DeviceFollowUpsStep>("device-follow-ups", TimeSpan.FromMinutes(1))
        .AddMaintenanceStep<DeviceHistoryOrphansStep>("device-history-orphans", TimeSpan.FromMinutes(10), TimeSpan.FromHours(1))
        .AddMaintenanceStep<MediaPathsStep>("media-paths", TimeSpan.FromMinutes(5));
}

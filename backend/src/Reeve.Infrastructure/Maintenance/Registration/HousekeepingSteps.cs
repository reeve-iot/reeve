using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Utility.Hours;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class HousekeepingSteps
{
    private static readonly TimeSpan Daily = TimeSpan.FromDays(1);

    public static IServiceCollection AddHousekeepingSteps(this IServiceCollection services, IConfiguration configuration) => services
        .AddWorkloadOrphans(configuration)
        .AddMaintenanceStep<MeterHoursStep>(MeterHoursStep.Name, TimeSpan.FromHours(1), TimeSpan.FromMinutes(10))
        .AddMaintenanceStep<WorkloadStorageClassSeedStep>("storage-class-seed", Daily)
        .AddMaintenanceStep<BlueprintValidationStep>("blueprint-validation", Daily, TimeSpan.FromMinutes(10))
        .AddMaintenanceStep<DiscoveryCleanUpStep>("discovery-clean-up", Daily, TimeSpan.FromMinutes(10))
        .AddMaintenanceStep<AuditRetentionStep>("audit-retention", Daily)
        .AddMaintenanceStep<BlockedEgressRetentionStep>("blocked-egress-retention", Daily)
        .AddMaintenanceStep<WorkloadTokenRetentionStep>("workload-token-retention", Daily)
        .AddMaintenanceStep<IdleSignInsStep>("idle-sign-ins", Daily, TimeSpan.FromMinutes(10));

    private static IServiceCollection AddWorkloadOrphans(this IServiceCollection services, IConfiguration configuration)
    {
        var sweep = configuration.GetSection(WorkloadOrphanSweepOptions.SectionName).Get<WorkloadOrphanSweepOptions>() ?? new();
        if (!sweep.Enabled)
        {
            return services;
        }

        return sweep.Interval > TimeSpan.Zero
            ? services.AddMaintenanceStep<WorkloadOrphansStep>("workload-orphans", sweep.Interval)
            : throw new InvalidOperationException(
                $"{WorkloadOrphanSweepOptions.SectionName}:{nameof(sweep.Interval)} must be longer than zero. To switch the sweep off, set {WorkloadOrphanSweepOptions.SectionName}:{nameof(sweep.Enabled)} to false.");
    }
}

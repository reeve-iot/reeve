using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Utility.Reconciling;

public static class UtilityMetersConfigGroup
{
    public static IServiceCollection AddUtilityMetersConfigGroup(this IServiceCollection services) =>
        services
            .AddConfigSnapshot<List<UtilityMeterRow>, UtilityMeterState>(
                ConfigGroup.UtilityMeters,
                (read, ct) => UtilityMeterStateLoader.LoadAsync(read.Db, ct),
                (rows, _) => UtilityMeterState.Of(rows))
            .AddConfigReaction<UtilityMeterState>(sp =>
            {
                var cluster = sp.GetRequiredService<IBackendCluster>();
                return (_, _) => cluster.AskForStepAsync(
                    MeterHoursStep.Name, "The meter hours cannot be asked to close before the backend cluster has started.");
            });
}

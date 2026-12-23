using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Utility.Reconciling;

public static class UtilityMetersConfigGroup
{
    public static IServiceCollection AddUtilityMetersConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<List<(Guid LogicalDeviceId, string MetricName)>, UtilityMeterState>(
            ConfigGroup.UtilityMeters,
            (read, ct) => UtilityMeterStateLoader.LoadAsync(read.Db, ct),
            (rows, _) => new UtilityMeterState(rows.ToFrozenSet()));
}

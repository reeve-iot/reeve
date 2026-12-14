using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public static partial class UnplacedNativeTypesReport
{
    public static async Task LogAtBootAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (services.GetRequiredService<ISafeModeState>().IsActive)
        {
            return;
        }

        var boot = services.GetRequiredService<NativePluginBoot>();
        var offered = boot.Factories.Keys.Concat(boot.InstancelessPluginTypeIds);
        using var scope = services.CreateScope();
        var unplaced = await UnplacedAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), offered, cancellationToken);
        if (unplaced.Count > 0)
        {
            LogUnplaced(services.GetRequiredService<ILogger<PluginPoolService>>(), string.Join(", ", unplaced));
        }
    }

    internal static async Task<List<string>> UnplacedAsync(
        ReeveDbContext db, IEnumerable<string> offeredTypeIds, CancellationToken cancellationToken)
    {
        var placed = (await db.PluginPoolAssignments.AsNoTracking()
                .Select(assignment => assignment.PluginTypeId)
                .ToListAsync(cancellationToken))
            .Select(PluginTypeState.Fold)
            .ToHashSet(StringComparer.Ordinal);
        return offeredTypeIds
            .Where(typeId => !placed.Contains(PluginTypeState.Fold(typeId)))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The native plugin types {PluginTypeIds} are not assigned to a pool and do not run. Assign each to a pool in Settings > Plugins > Pools; an assigned type starts without a restart.")]
    private static partial void LogUnplaced(ILogger logger, string pluginTypeIds);
}

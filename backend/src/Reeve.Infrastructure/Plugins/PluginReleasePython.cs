using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Python;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginReleasePython
{
    public static async Task<IReadOnlyDictionary<Guid, PluginReleasePythonDto>> ReadAsync(
        ReeveDbContext db, IWorkloadInstanceRepository workloads, IReadOnlyCollection<PluginRepositoryRelease> releases,
        ILogger logger, CancellationToken cancellationToken)
    {
        var plugins = new Dictionary<Guid, PythonPlugin>();
        foreach (var release in releases)
        {
            if (PluginReleaseManifest.TryParseManifest(release.ManifestJson, logger)?.PythonPlugin is { } plugin)
                plugins.Add(release.Id, plugin);
        }

        if (plugins.Count == 0)
            return new Dictionary<Guid, PluginReleasePythonDto>();

        var pools = await PoolPython.ReadDeployedAsync(db, workloads, cancellationToken);
        var typeIds = plugins.Values.Select(plugin => plugin.PluginTypeId).Distinct(StringComparer.Ordinal).ToList();
        var placed = await db.PluginPoolAssignments.AsNoTracking()
            .Where(assignment => typeIds.Contains(assignment.PluginTypeId))
            .ToDictionaryAsync(assignment => assignment.PluginTypeId, assignment => assignment.PoolId, StringComparer.Ordinal, cancellationToken);
        return plugins.ToDictionary(
            entry => entry.Key,
            entry => Judge(entry.Value, pools, placed.GetValueOrDefault(entry.Value.PluginTypeId)));
    }

    private static PluginReleasePythonDto Judge(PythonPlugin plugin, IReadOnlyList<PoolPython> pools, string? placedPoolId)
    {
        var unfit = pools
            .Select(pool => (pool.PoolId, Reason: pool.RefusalOf(plugin)))
            .Where(pool => pool.Reason is not null)
            .Select(pool => new PluginPoolPythonRefusalDto(pool.PoolId, pool.Reason!))
            .ToList();
        var refusal = placedPoolId is not null
            ? unfit.FirstOrDefault(pool => string.Equals(pool.PoolId, placedPoolId, StringComparison.Ordinal))?.Reason
            : unfit.Count > 0 && unfit.Count == pools.Count ? PythonFit.RefusalByEveryPool(plugin) : null;
        return new PluginReleasePythonDto(plugin.Needed.ToString(), unfit, refusal);
    }
}

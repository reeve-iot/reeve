using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginHost.Protocol.Python;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed record PoolPython(string PoolId, bool HasSetting, PythonChoice? Choice)
{
    private const string Parameter = "python";

    public string? Shown => (HasSetting, Choice) switch
    {
        (false, _) => null,
        (true, null) => "No Python",
        (true, { Minor: null }) => "Latest Python",
        (true, { } choice) => choice.ToString(),
    };

    public string? RefusalOf(PythonPlugin plugin) =>
        HasSetting ? PythonFit.RefusalBySetting(plugin, PoolId, Choice) : null;

    public static async Task<PoolPython> ReadAsync(
        ReeveDbContext db, IWorkloadInstanceRepository workloads, string poolId, CancellationToken cancellationToken)
    {
        var applicationId = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.Id == poolId)
            .Select(pool => pool.ApplicationId)
            .SingleOrDefaultAsync(cancellationToken);
        return await ReadAsync(workloads, poolId, applicationId, cancellationToken);
    }

    public static async Task<PoolPython> ReadAsync(
        IWorkloadInstanceRepository workloads, string poolId, Guid? applicationId, CancellationToken cancellationToken)
    {
        var rows = applicationId is { } id ? await workloads.ListByPluginInstanceAsync(id, cancellationToken) : [];
        return rows.Count == 0
            ? new PoolPython(poolId, HasSetting: false, Choice: null)
            : new PoolPython(poolId, HasSetting: true, PythonChoice.Find(rows[0].GetResolvedParameters().GetValueOrDefault(Parameter)));
    }

    public static async Task<IReadOnlyList<PoolPython>> ReadDeployedAsync(
        ReeveDbContext db, IWorkloadInstanceRepository workloads, CancellationToken cancellationToken)
    {
        var rows = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.ApplicationId != null)
            .OrderBy(pool => pool.Id)
            .Select(pool => new { pool.Id, pool.ApplicationId })
            .ToListAsync(cancellationToken);
        var pools = new List<PoolPython>(rows.Count);
        foreach (var row in rows)
        {
            pools.Add(await ReadAsync(workloads, row.Id, row.ApplicationId, cancellationToken));
        }

        return pools;
    }
}

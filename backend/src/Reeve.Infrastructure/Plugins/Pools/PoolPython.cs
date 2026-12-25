using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginHost.Protocol.Python;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed record PoolPython(string PoolId, bool HasSetting, PythonChoice? Choice)
{
    private const string Parameter = "python";

    public string? RefusalOf(PythonPlugin plugin) =>
        HasSetting ? PythonFit.RefusalBySetting(plugin, PoolId, Choice) : null;

    public static async Task<PoolPython> ReadAsync(
        ReeveDbContext db, IWorkloadInstanceRepository workloads, string poolId, CancellationToken cancellationToken)
    {
        var applicationId = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.Id == poolId)
            .Select(pool => pool.ApplicationId)
            .SingleOrDefaultAsync(cancellationToken);
        var rows = applicationId is { } id ? await workloads.ListByPluginInstanceAsync(id, cancellationToken) : [];
        return rows.Count == 0
            ? new PoolPython(poolId, HasSetting: false, Choice: null)
            : new PoolPython(poolId, HasSetting: true, PythonChoice.Find(rows[0].GetResolvedParameters().GetValueOrDefault(Parameter)));
    }
}

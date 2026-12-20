using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPoolTypeReleases
{
    Task ReleaseEverywhereAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task ReleaseOutsideAssignedPoolAsync(IEnumerable<string> pluginTypeIds, CancellationToken cancellationToken);
}

internal sealed partial class PoolTypeReleases(
    Func<IPoolClientRoster> roster, IPoolAssignments assignments, TimeProvider clock, ILogger<PoolTypeReleases> logger) : IPoolTypeReleases
{
    public static readonly TimeSpan Bound = PoolDeadlines.Call;

    public Task ReleaseEverywhereAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        ReleaseAsync([(pluginTypeId, roster().Connected())], cancellationToken);

    public Task ReleaseOutsideAssignedPoolAsync(IEnumerable<string> pluginTypeIds, CancellationToken cancellationToken)
    {
        var pools = roster().Connected();
        return ReleaseAsync(
            [.. pluginTypeIds.Distinct(StringComparer.OrdinalIgnoreCase).Select(typeId =>
                (typeId, (IReadOnlyList<ConnectedPool>)[.. pools.Where(pool => !string.Equals(pool.PoolId, assignments.PoolOf(typeId), StringComparison.Ordinal))]))],
            cancellationToken);
    }

    private async Task ReleaseAsync(IReadOnlyList<(string TypeId, IReadOnlyList<ConnectedPool> Pools)> releases, CancellationToken cancellationToken) =>
        await Task.WhenAll(releases.SelectMany(release => release.Pools.Select(pool => ReleaseInAsync(pool, release.TypeId, cancellationToken)))).ConfigureAwait(false);

    private async Task ReleaseInAsync(ConnectedPool pool, string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = new CancellationTokenSource(Bound, clock);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            await pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).ReleaseType(pluginTypeId).WaitAsync(bound.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogNotReleased(logger, pool.PoolId, pluginTypeId, exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool '{PoolId}' did not release the plugin type {PluginTypeId} ({ExceptionType}); it stays loaded there until the pool restarts.")]
    private static partial void LogNotReleased(ILogger logger, string poolId, string pluginTypeId, string exceptionType);
}

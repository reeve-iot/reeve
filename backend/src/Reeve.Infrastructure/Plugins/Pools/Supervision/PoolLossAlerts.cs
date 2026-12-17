using Reeve.Application.Alerts;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolLossAlerts
{
    Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken);
}

internal sealed class OpenPoolLossAlerts(IOpenAlertReader openAlerts) : IPoolLossAlerts
{
    private const string Kind = "plugin.pool_not_connected";
    private const string PoolParameter = "poolId";

    public async Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken)
    {
        var open = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
        return open.Select(alert => alert.Parameters.GetValueOrDefault(PoolParameter)).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }
}

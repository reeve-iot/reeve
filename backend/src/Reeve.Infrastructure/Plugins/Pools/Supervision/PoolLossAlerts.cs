using System.Text.Json;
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
    private const string LostEverywhereProperty = "lostEverywhere";

    public async Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken)
    {
        var open = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
        return open.Where(alert => LostEverywhere(alert.MetadataJson))
            .Select(alert => alert.Parameters.GetValueOrDefault(PoolParameter)).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    internal static bool LostEverywhere(string? metadataJson)
    {
        if (metadataJson is null)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.TryGetProperty(LostEverywhereProperty, out var flag) && flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

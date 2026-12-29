using System.Text.Json;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolLossAlerts
{
    IReadOnlySet<string>? Remembered();

    Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken);
}

internal sealed class OpenPoolLossAlerts(IOpenAlertReader openAlerts, IConfigView<OpenAlertState> remembered) : IPoolLossAlerts
{
    private const string Kind = "plugin.pool_not_connected";
    private const string PoolParameter = "poolId";
    private const string LostEverywhereProperty = "lostEverywhere";

    public IReadOnlySet<string>? Remembered() => remembered.TryGet() is { } state ? LostPools(state.Open([Kind])) : null;

    public async Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken) =>
        LostPools(await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false));

    private static HashSet<string> LostPools(IReadOnlyList<OpenAlertRef> open) =>
        open.Where(alert => LostEverywhere(alert.MetadataJson))
            .Select(alert => alert.Parameters.GetValueOrDefault(PoolParameter)).OfType<string>().ToHashSet(StringComparer.Ordinal);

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

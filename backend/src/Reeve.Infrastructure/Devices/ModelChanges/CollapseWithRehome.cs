using System.Text.Json;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class CollapseWithRehome
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<DeviceModelCollapseDeferred?> QueueAsync(IDeviceModelJobStore jobs, CollapseRequest? collapse,
        Guid sourceId, Guid targetDeviceId, CancellationToken cancellationToken)
    {
        if (collapse is null) return null;
        await jobs.EnqueueCollapseInTransactionAsync(sourceId, targetDeviceId, WriteRequest(collapse), cancellationToken).ConfigureAwait(false);
        return new DeviceModelCollapseDeferred(targetDeviceId,
            collapse.Replacements.Select(item => item.OldSourceId).Concat(collapse.ReplacedSourceIds).Distinct(StringComparer.Ordinal).ToList());
    }

    public static string WriteRequest(CollapseRequest request) => JsonSerializer.Serialize(request, Json);

    public static CollapseRequest? ReadRequest(string options)
    {
        try
        {
            var request = JsonSerializer.Deserialize<CollapseRequest>(options, Json);
            return request is { Replacements: not null, ReplacedSourceIds: not null, NewSourceExternalId: not null } ? request : null;
        }
        catch (JsonException) { return null; }
    }
}

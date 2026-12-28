using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Automations.Blocks;

internal static class RecentCommandedValue
{
    public static DeviceCommandValue? Of(
        IReadOnlyList<AcceptedDeviceCommand> newestFirst, string key, string? supersededBy = null) =>
        newestFirst.Select(command => ValueOf(command.PayloadJson, key, supersededBy)).FirstOrDefault(value => value is not null);

    private static DeviceCommandValue? ValueOf(string payloadJson, string key, string? supersededBy)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        if (payload.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        var values = payload.RootElement.Deserialize<DeviceCommandValue[]>(JsonSerializerOptions.Web)!;
        return values.FirstOrDefault(value => value.Key == key) ?? values.FirstOrDefault(value => value.Key == supersededBy);
    }
}

using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Automations;

internal static class TriggerDeviceReference
{
    public static Guid? Read(AutomationTrigger trigger) => Read(trigger.ConfigurationJson);

    public static Guid? Read(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(configurationJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("deviceId", out var element))
                return null;

            var raw = element.ValueKind == JsonValueKind.String ? StoredJsonString.Read(element) : element.GetRawText();
            return Guid.TryParse(raw, out var deviceId) ? deviceId : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

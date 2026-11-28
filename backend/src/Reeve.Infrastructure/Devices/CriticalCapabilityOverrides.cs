using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Devices;

internal static class CriticalCapabilityOverrides
{
    internal static CapabilityAvailabilityDescriptor? Apply(
        CapabilityAvailabilityDescriptor? descriptor,
        string? criticalCapabilityKeysJson)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(criticalCapabilityKeysJson))
        {
            return descriptor;
        }

        var criticalKeys = TryParse(criticalCapabilityKeysJson);
        if (criticalKeys is null || criticalKeys.Length == 0)
        {
            return descriptor;
        }

        List<CapabilityAvailability>? rebuiltCapabilities = null;

        for (var i = 0; i < descriptor.Capabilities.Count; i++)
        {
            var cap = descriptor.Capabilities[i];
            var shouldBeCritical = IsFlagged(criticalKeys, cap.Key);

            if (shouldBeCritical == cap.IsCritical)
            {
                if (rebuiltCapabilities is not null)
                {
                    rebuiltCapabilities[i] = cap;
                }

                continue;
            }

            rebuiltCapabilities ??= new List<CapabilityAvailability>(descriptor.Capabilities);
            rebuiltCapabilities[i] = cap with { IsCritical = shouldBeCritical };
        }

        return rebuiltCapabilities is null
            ? descriptor
            : descriptor with { Capabilities = rebuiltCapabilities };
    }

    private static string[]? TryParse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsFlagged(string[] criticalKeys, string capabilityKey)
    {
        foreach (var key in criticalKeys)
        {
            if (string.Equals(key, capabilityKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

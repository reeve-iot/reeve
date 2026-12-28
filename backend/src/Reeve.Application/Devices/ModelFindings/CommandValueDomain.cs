using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelFindings;

public static class CommandValueDomain
{
    public static string? EnumTokenViolation(string key, string token, CanonicalCapabilityDescriptor catalogEntry, CapabilityAvailability instance)
    {
        if (catalogEntry.AllowedTokens is null || !catalogEntry.AllowedTokens.Contains(token, StringComparer.Ordinal))
        {
            return $"Token '{token}' is not an allowed value for capability '{key}'.";
        }

        return TokenSetMemberViolation(key, token, instance);
    }

    public static string? TokenSetMemberViolation(string key, string token, CapabilityAvailability instance) =>
        instance.AllowedTokens is not null && !instance.AllowedTokens.Contains(token, StringComparer.Ordinal)
            ? $"Token '{token}' is not an allowed value for capability '{key}' on this device."
            : null;

    public static string? NumberViolation(string key, double number, CanonicalCapabilityDescriptor catalogEntry, CapabilityAvailability instance)
    {
        var (effectiveMin, effectiveMax) = NumberRange(catalogEntry, instance);

        if (effectiveMin is double min && number < min) return $"Value {number} for capability '{key}' is below the minimum of {min}.";
        if (effectiveMax is double max && number > max) return $"Value {number} for capability '{key}' is above the maximum of {max}.";
        return null;
    }

    public static (double? Min, double? Max) NumberRange(CanonicalCapabilityDescriptor catalogEntry, CapabilityAvailability instance)
    {
        var effectiveMin = (catalogEntry.Min, instance.Min) switch
        {
            (double c, double i) => Math.Max(c, i),
            (double c, null) => c,
            (null, double i) => i,
            _ => (double?)null,
        };
        var effectiveMax = (catalogEntry.Max, instance.Max) switch
        {
            (double c, double i) => Math.Min(c, i),
            (double c, null) => c,
            (null, double i) => i,
            _ => (double?)null,
        };
        return (effectiveMin, effectiveMax);
    }

    public static bool Fits(DeviceCommandValue value, CanonicalCapabilityDescriptor? catalogEntry, CapabilityAvailability instance)
    {
        if (catalogEntry is null || value.Kind != catalogEntry.Kind) return true;

        return catalogEntry.Kind switch
        {
            CapabilityKind.Enum => value.TokenValue is null || EnumTokenViolation(value.Key, value.TokenValue, catalogEntry, instance) is null,
            CapabilityKind.Number => value.NumberValue is not double number || !double.IsFinite(number)
                || NumberViolation(value.Key, number, catalogEntry, instance) is null,
            CapabilityKind.TokenSet => value.TokensValue is null
                || value.TokensValue.All(token => token is null || TokenSetMemberViolation(value.Key, token, instance) is null),
            _ => true,
        };
    }
}

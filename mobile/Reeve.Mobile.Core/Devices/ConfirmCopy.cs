using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public static class ConfirmCopy
{
    public static string Text(string label, DeviceCommandValue value, string? unit)
        => $"Set {label} to {Value(value, unit)}?";

    public static string Text(IEnumerable<(string Label, DeviceCommandValue Value, string? Unit)> parts)
        => $"Set {string.Join(", ", parts.Select(part => $"{part.Label} to {Value(part.Value, part.Unit)}"))}?";

    public static string Value(DeviceCommandValue value, string? unit) => value.Kind switch
    {
        CapabilityKind.Toggle => value.BoolValue == true ? CanonicalValueFormatter.ToggleOn : CanonicalValueFormatter.ToggleOff,
        CapabilityKind.Number => value.NumberValue is double number ? CanonicalValueFormatter.Number(number, unit) : CanonicalValueFormatter.Missing,
        CapabilityKind.Enum => CanonicalValueFormatter.Token(value.TokenValue, CanonicalValueFormatter.Missing),
        CapabilityKind.OpenEnum => CanonicalValueFormatter.Token(value.TextValue, CanonicalValueFormatter.Missing),
        CapabilityKind.Text => string.IsNullOrEmpty(value.TextValue) ? "empty" : $"“{value.TextValue}”",
        CapabilityKind.TokenSet => CanonicalValueFormatter.TokenSet(value.TokensValue ?? []),
        CapabilityKind.Color => Swatch(value) ?? CanonicalValueFormatter.Missing,
        _ => CanonicalValueFormatter.Missing,
    };

    public static string? Swatch(DeviceCommandValue value)
        => value.ColorValue is { } color ? $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}" : null;
}

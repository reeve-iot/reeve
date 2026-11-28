using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public readonly record struct CanonicalCapabilityValue
{
    private CanonicalCapabilityValue(CapabilityKind kind, bool boolean, double number, string? text)
    {
        Kind = kind;
        Boolean = boolean;
        Number = number;
        Text = text;
    }

    public CapabilityKind Kind { get; }

    public bool Boolean { get; }

    public double Number { get; }

    public string? Text { get; }

    internal static CanonicalCapabilityValue Toggle(bool value) => new(CapabilityKind.Toggle, value, 0d, null);

    internal static CanonicalCapabilityValue OfNumber(double value) => new(CapabilityKind.Number, false, value, null);

    internal static CanonicalCapabilityValue Enum(string token) => new(CapabilityKind.Enum, false, 0d, token);

    internal static CanonicalCapabilityValue OfText(string text) => new(CapabilityKind.Text, false, 0d, text);

    internal static CanonicalCapabilityValue OfOpenEnum(string text) => new(CapabilityKind.OpenEnum, false, 0d, text);

    public string ToCanonicalString() => Kind switch
    {
        CapabilityKind.Toggle => Boolean ? "true" : "false",
        CapabilityKind.Number => Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => Text ?? string.Empty,
    };
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Automations.Triggers;

public enum StateChangeValueForm
{
    Text,
    Number,
    HelperJson,
}

public sealed class StateChangeValue
{
    private StateChangeValue(string? raw, StateChangeValueForm form)
    {
        Raw = raw;
        Form = form;
        Magnitude = TryParseNumber(raw, out var magnitude) ? magnitude : null;
        Number = raw is null ? null : ReadNumber(raw, form);
        Text = form == StateChangeValueForm.HelperJson && raw is not null && TryDecodeJsonString(raw, out var text) ? text : null;
    }

    public string? Raw { get; }

    public StateChangeValueForm Form { get; }

    public double? Magnitude { get; }

    public double? Number { get; }

    public string? Text { get; }

    public static StateChangeValue Of(string? raw, StateChangeValueForm form) => new(raw, form);

    public static StateChangeValueForm FormOfCapability(string? canonicalCapabilityKey) =>
        canonicalCapabilityKey is not null
            && PropertyTargets.TryResolveKey(canonicalCapabilityKey, out var entry)
            && entry.Kind == CapabilityKind.Number
            ? StateChangeValueForm.Number
            : StateChangeValueForm.Text;

    internal static double? ReadNumber(string value, StateChangeValueForm form) => form switch
    {
        StateChangeValueForm.Number => TryParseNumber(value, out var number) ? number : null,
        StateChangeValueForm.HelperJson => ReadJsonNumber(value),
        _ => null,
    };

    internal static bool TryParseNumber(string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    internal static bool TryDecodeJsonString(string text, out string? decoded)
    {
        decoded = null;
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '"' || trimmed[^1] != '"')
        {
            return false;
        }

        try
        {
            decoded = JsonSerializer.Deserialize<string>(trimmed);
            return decoded is not null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static double? ReadJsonNumber(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || (trimmed[0] != '-' && !char.IsAsciiDigit(trimmed[0])))
        {
            return null;
        }

        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text));
            return reader.Read()
                && reader.TokenType == JsonTokenType.Number
                && reader.TryGetDouble(out var number)
                && !reader.Read()
                ? number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

using System.Globalization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public static class CanonicalValueFormatter
{
    public const string Missing = "—";

    public const string ToggleOn = "On";

    public const string ToggleOff = "Off";

    private static readonly Dictionary<string, string> UnitSymbols = new(StringComparer.Ordinal)
    {
        ["percent"] = "%",
        ["celsius"] = "°C",
        ["fahrenheit"] = "°F",
        ["kelvin"] = "K",
        ["watt"] = "W",
        ["watt_hour"] = "Wh",
        ["kilowatt_hour"] = "kWh",
        ["volt"] = "V",
        ["ampere"] = "A",
        ["lux"] = "lx",
        ["pascal"] = "Pa",
        ["hectopascal"] = "hPa",
        ["percent_relative_humidity"] = "%",
        ["microgram_per_cubic_meter"] = "µg/m³",
        ["becquerel_per_cubic_meter"] = "Bq/m³",
        ["currency_per_kilowatt_hour"] = "/kWh",
        ["cubic_meter_per_hour"] = "m³/h",
        ["decibel"] = "dB",
        ["parts_per_million"] = "ppm",
        ["ppm"] = "ppm",
        ["degree"] = "°",
        ["m3"] = "m³",
        ["second"] = "s",
        ["minute"] = "min",
        ["day"] = "d",
        ["fps"] = "fps",
        ["index"] = "",
        ["lqi"] = "",
        ["count"] = "",
    };

    public static bool IsMappedUnit(string? unit)
        => !string.IsNullOrEmpty(unit) && UnitSymbols.ContainsKey(unit);

    public static string Unit(string? unit)
        => string.IsNullOrEmpty(unit) ? string.Empty : UnitSymbols.GetValueOrDefault(unit, unit);

    public const string SymbolSpace = " ";

    private const int DefaultDigits = 2;

    private static readonly Dictionary<string, int> UnitDigits = new(StringComparer.Ordinal)
    {
        ["percent"] = 0,
        ["percent_relative_humidity"] = 0,
        ["degree"] = 0,
        ["kelvin"] = 0,
        ["celsius"] = 1,
        ["fahrenheit"] = 1,
        ["watt"] = 0,
        ["watt_hour"] = 0,
        ["kilowatt_hour"] = 2,
        ["volt"] = 1,
        ["ampere"] = 2,
        ["lux"] = 0,
        ["pascal"] = 0,
        ["hectopascal"] = 0,
        ["decibel"] = 0,
        ["parts_per_million"] = 0,
        ["ppm"] = 0,
        ["becquerel_per_cubic_meter"] = 0,
        ["currency_per_kilowatt_hour"] = 3,
        ["microgram_per_cubic_meter"] = 1,
        ["cubic_meter_per_hour"] = 1,
        ["index"] = 1,
        ["minute"] = 1,
        ["fps"] = 0,
        ["day"] = 0,
        ["lqi"] = 0,
        ["count"] = 0,
    };

    private static readonly Dictionary<string, (double Below, int Digits)> SmallValueDigits = new(StringComparer.Ordinal)
    {
        ["volt"] = (10, 2),
        ["watt"] = (10, 1),
        ["lux"] = (10, 1),
        ["ampere"] = (1, 3),
    };

    private static readonly Dictionary<string, string> SymbolTokens = BuildSymbolTokens();

    private static Dictionary<string, string> BuildSymbolTokens()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in UnitDigits.Keys)
        {
            if (UnitSymbols.TryGetValue(token, out var symbol) && symbol.Length > 0)
            {
                map.TryAdd(symbol, token);
            }
        }

        return map;
    }

    public static int FractionDigits(string? unit, double? value = null)
    {
        if (string.IsNullOrEmpty(unit))
        {
            return DefaultDigits;
        }

        var token = UnitDigits.ContainsKey(unit) ? unit : SymbolTokens.GetValueOrDefault(unit);
        if (token is null)
        {
            return DefaultDigits;
        }

        var digits = UnitDigits[token];
        return value is double v && SmallValueDigits.TryGetValue(token, out var small) && Math.Abs(v) < small.Below
            ? Math.Max(digits, small.Digits)
            : digits;
    }

    private static double RoundHalfAway(double value, int digits)
    {
        var rounded = Math.Abs(value) >= 1e20
            ? Math.Round(value, digits, MidpointRounding.AwayFromZero)
            : (double)Math.Round(FifteenSignificantDigits(value), digits, MidpointRounding.AwayFromZero);
        return rounded == 0d ? 0d : rounded;
    }

    private static decimal FifteenSignificantDigits(double value)
    {
        Span<char> text = stackalloc char[32];
        value.TryFormat(text, out var written, "G15", CultureInfo.InvariantCulture);
        return decimal.Parse(text[..written], NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    public static string NumberValue(double value, string? unit) =>
        double.IsFinite(value)
            ? RoundHalfAway(value, FractionDigits(unit, value)).ToString("#,##0.###", CultureInfo.CurrentCulture)
            : Missing;

    public static string Number(double value, string? unit)
    {
        if (!double.IsFinite(value))
        {
            return Missing;
        }

        var scaled = value;
        var token = unit;
        if (unit == "watt_hour" && Math.Abs(RoundHalfAway(value, FractionDigits(unit, value))) >= 1000d)
        {
            scaled = value / 1000d;
            token = "kilowatt_hour";
        }

        var number = NumberValue(scaled, token);
        var symbol = Unit(token);
        if (symbol.Length == 0)
        {
            return number;
        }

        return symbol == "°" ? number + symbol : number + SymbolSpace + symbol;
    }

    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            return Missing;
        }

        if (seconds < 60)
        {
            return Math.Round(seconds, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.CurrentCulture) + SymbolSpace + "s";
        }

        var totalMinutes = (int)Math.Ceiling(seconds / 60);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (hours == 0)
        {
            return minutes.ToString(CultureInfo.CurrentCulture) + SymbolSpace + "min";
        }

        var hoursText = hours.ToString(CultureInfo.CurrentCulture) + SymbolSpace + "h";
        return minutes == 0 ? hoursText : hoursText + " " + minutes.ToString(CultureInfo.CurrentCulture) + SymbolSpace + "min";
    }

    public static string Token(string? token, string emptyFallback)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return emptyFallback;
        }

        var words = token.Replace('_', ' ').Replace('-', ' ').Trim();
        if (words.Length == 0)
        {
            return emptyFallback;
        }

        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    public static string Value(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        string key,
        string? unit = null,
        AreaNaming? areas = null)
    {
        if (state is null || !state.TryGetValue(key, out var value) || value is null)
        {
            return Missing;
        }

        if (areas is not null && AreaNaming.IsAreaKey(key) && TryAreaValue(value, areas, out var areaText))
        {
            return areaText;
        }

        return FormatKind(value, unit);
    }

    private static bool TryAreaValue(CanonicalCapabilityStateValue value, AreaNaming areas, out string text)
    {
        switch (value)
        {
            case { Kind: CapabilityKind.TokenSet, Tokens: { } tokens }:
                text = tokens.Count == 0 ? "All" : string.Join(", ", tokens.Select(areas.NameOf));
                return true;
            case { Kind: CapabilityKind.OpenEnum, Text: { } area } when !string.IsNullOrWhiteSpace(area):
                text = areas.NameOf(area);
                return true;
        }

        text = string.Empty;
        return false;
    }

    private static string FormatKind(CanonicalCapabilityStateValue value, string? unit) =>
        value.Kind switch
        {
            CapabilityKind.Toggle => value.Toggle == true ? ToggleOn : ToggleOff,
            CapabilityKind.Number => value.Number is double n ? Number(n, unit) : Missing,
            CapabilityKind.Enum or CapabilityKind.OpenEnum => Token(value.Text, Missing),
            CapabilityKind.Text => value.Text ?? Missing,
            CapabilityKind.Color => value.Color is { } c ? $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}" : Missing,
            CapabilityKind.TokenSet => value.Tokens is null ? Missing : TokenSet(value.Tokens),
            _ => value.Text ?? Missing,
        };

    public static string TokenSet(IReadOnlyList<string> tokens) =>
        tokens.Count == 0 ? "All" : string.Join(", ", tokens.Select(t => Token(t, t)));
}

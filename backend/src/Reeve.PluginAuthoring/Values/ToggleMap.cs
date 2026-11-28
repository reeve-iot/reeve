namespace Reeve.PluginAuthoring.Values;

/// <summary>Maps a vendor on/off wire value to a canonical bool — Recognizes ON/OFF, true/false, 1/0, yes/no, open/close (case-insensitive), JSON booleans, and numbers (non-zero = true). An unrecognized value is never silently false — TryToBool returns null, ToBool throws, so a driver decides rather than guesses.</summary>
public static class ToggleMap
{
    private static readonly HashSet<string> TruthyTokens =
        new(StringComparer.OrdinalIgnoreCase) { "ON", "true", "1", "yes", "open" };

    private static readonly HashSet<string> FalsyTokens =
        new(StringComparer.OrdinalIgnoreCase) { "OFF", "false", "0", "no", "close" };

    /// <summary>Tries to map a vendor on/off string to a canonical bool. Returns null for null,
    /// whitespace, or any unrecognised value — never a silent guess.</summary>
    public static bool? TryToBool(string? vendorValue)
    {
        if (string.IsNullOrWhiteSpace(vendorValue))
        {
            return null;
        }

        var trimmed = vendorValue.Trim();
        if (TruthyTokens.Contains(trimmed))
        {
            return true;
        }

        if (FalsyTokens.Contains(trimmed))
        {
            return false;
        }

        return null;
    }

    /// <summary>Strictly maps a vendor on/off string to a canonical bool, throwing FormatException on an
    /// unrecognised value. Use TryToBool for the non-throwing path.</summary>
    public static bool ToBool(string vendorValue) =>
        TryToBool(vendorValue)
        ?? throw new FormatException(
            $"Vendor value '{vendorValue}' is not a recognised on/off form (expected one of ON/OFF, true/false, 1/0, yes/no, open/close).");

    /// <summary>Maps a vendor numeric flag to a canonical bool: non-zero ⇒ true, zero ⇒ false.</summary>
    public static bool ToBool(double vendorValue) => vendorValue != 0;

    /// <summary>Maps a vendor JSON boolean to a canonical bool (identity) — for a uniform call shape
    /// alongside the string/number overloads.</summary>
    public static bool ToBool(bool vendorValue) => vendorValue;
}

namespace Reeve.Mobile.Core.Devices;

public static class ClimateWords
{
    public static string? Action(string? runningState) => runningState?.ToLowerInvariant() switch
    {
        "cool" => "Cooling",
        "heat" or "preheating" => "Heating",
        _ => null,
    };

    public static string Mode(string token) => token.ToLowerInvariant() switch
    {
        "system_off" or "off" => "Off",
        "fan_only" => "Fan",
        _ => CanonicalValueFormatter.Token(token, token),
    };

    public static string? Badge(string? mode, string? runningState)
    {
        if (IsOff(mode))
        {
            return "Off";
        }

        if (Action(runningState) is { } action)
        {
            return action;
        }

        if (!string.IsNullOrWhiteSpace(runningState))
        {
            return CanonicalValueFormatter.Token(runningState, runningState);
        }

        return string.IsNullOrWhiteSpace(mode) ? null : Mode(mode);
    }

    public static bool SameMode(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || (IsOff(a) && IsOff(b));

    public static bool IsOff(string? mode) =>
        string.Equals(mode, "system_off", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);
}

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Parses and formats canonical channel <c>isOn</c> property keys with canonical non-negative indexes.</summary>
public static class CanonicalPropertyKey
{
    /// <summary>Parses a canonical <c>isOn</c> channel key into its device type path, channel number and member.</summary>
    public static bool TryParse(string key, out string deviceTypePath, out int channelNumber,
        out string propertyMember)
    {
        deviceTypePath = string.Empty;
        channelNumber = 0;
        propertyMember = string.Empty;
        if (string.IsNullOrEmpty(key)) return false;

        const string marker = ".channels[";
        var markerIndex = key.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex <= 0) return false;

        var numberStart = markerIndex + marker.Length;
        var closeIndex = key.IndexOf(']', numberStart);
        if (closeIndex < 0 || closeIndex + 1 >= key.Length || key[closeIndex + 1] != '.') return false;

        var path = key.AsSpan(0, markerIndex);
        var numberText = key.AsSpan(numberStart, closeIndex - numberStart);
        var memberText = key.AsSpan(closeIndex + 2);
        if (!IsPath(path) || !memberText.SequenceEqual("isOn") ||
            (numberText.Length > 1 && numberText[0] == '0')) return false;
        if (!int.TryParse(numberText,
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var parsedNumber)) return false;

        deviceTypePath = path.ToString();
        channelNumber = parsedNumber;
        propertyMember = "isOn";
        return true;
    }

    /// <summary>Formats a channel-member key from its components.</summary>
    public static string Format(string deviceTypePath, int channelNumber, string propertyMember)
        => $"{deviceTypePath}.channels[{channelNumber}].{propertyMember}";

    private static bool IsPath(ReadOnlySpan<char> value)
    {
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i != value.Length && value[i] != '.') continue;
            if (!IsIdentifier(value[start..i])) return false;
            start = i + 1;
        }
        return true;
    }

    private static bool IsIdentifier(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || !(char.IsAsciiLetter(value[0]) || value[0] == '_')) return false;
        foreach (var c in value[1..])
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }
}

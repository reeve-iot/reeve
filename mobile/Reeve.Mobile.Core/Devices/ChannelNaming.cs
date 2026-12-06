using System.Text.RegularExpressions;

namespace Reeve.Mobile.Core.Devices;

public static partial class ChannelNaming
{
    private const string FallbackLabel = "Channel";

    [GeneratedRegex(@"^(?:state|channel|gang|ch|state[\s_-]*l?[0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericName { get; }

    public static bool IsUnlabelled(string? label)
    {
        var trimmed = (label ?? string.Empty).Trim();
        return trimmed.Length == 0 || GenericName.IsMatch(trimmed);
    }

    public static IReadOnlyList<ChannelName> Resolve(IReadOnlyList<string?> declared)
    {
        ArgumentNullException.ThrowIfNull(declared);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in declared)
        {
            var key = label ?? string.Empty;
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return declared
            .Select((label, position) =>
            {
                var raw = label ?? string.Empty;
                var isFallback = IsUnlabelled(raw);
                var needsOrdinal = isFallback || counts[raw] > 1;
                var baseName = isFallback ? FallbackLabel : raw;
                return new ChannelName(needsOrdinal ? $"{baseName} {position + 1}" : baseName, isFallback);
            })
            .ToArray();
    }
}

public readonly record struct ChannelName(string Text, bool IsFallback);

public static class ChannelSheetCopy
{
    public static string TurnOffText(int controllableChannels) => controllableChannels switch
    {
        <= 1 => "Turn off",
        2 => "Turn both off",
        _ => "Turn all off",
    };

    public static string? Hint(int controllableChannels) => controllableChannels >= 2 ? "Tap a channel to switch it." : null;

    public static string? NumberingNote(int channels, bool anyFallback) =>
        anyFallback && channels >= 2
            ? "A channel the device does not name is numbered in the order the device reports its channels."
            : null;
}

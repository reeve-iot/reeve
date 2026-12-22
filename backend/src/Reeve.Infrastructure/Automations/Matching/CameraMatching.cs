using System.Globalization;
using Reeve.Infrastructure.Automations.Fires;

namespace Reeve.Infrastructure.Automations.Matching;

internal static class CameraMatching
{
    public static TimeSpan? MinimumInterval(IReadOnlyDictionary<string, string> config) =>
        int.TryParse(
            config.GetValueOrDefault("cooldownSeconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
        && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    public static FireInterval? IntervalFor(TimeSpan? length, params ReadOnlySpan<string?> subject) =>
        length is { } interval ? new FireInterval(Subject(subject), interval) : null;

    public static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Subject(ReadOnlySpan<string?> parts) =>
        string.Join('|', parts).ToLowerInvariant();
}

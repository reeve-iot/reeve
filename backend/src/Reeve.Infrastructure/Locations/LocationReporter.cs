using Reeve.Contracts;

namespace Reeve.Infrastructure.Locations;

internal static class LocationReporter
{
    internal const int MaxPerUser = 10;

    private const string DefaultSuffix = "default";

    private const string TokenLabelPrefix = "pat:";

    public static string? NormaliseLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;

        var normalised = label.Trim().ToLowerInvariant();
        return normalised is DefaultSuffix or ReporterLabels.Unlabelled ? null : normalised;
    }

    public static string? ReporterLabelFor(string? sentLabel, Guid? accessTokenId)
    {
        var label = NormaliseLabel(sentLabel);
        if (label is not null && label.StartsWith(TokenLabelPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"A reporter label starting with '{TokenLabelPrefix}' is reserved for reports keyed by their access token.", nameof(sentLabel));
        }

        return label ?? (accessTokenId is { } tokenId ? $"{TokenLabelPrefix}{tokenId:N}" : null);
    }

    public static Guid? TokenOf(string? label) =>
        label is not null
            && label.StartsWith(TokenLabelPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(label[TokenLabelPrefix.Length..], "N", out var tokenId)
            ? tokenId
            : null;

    public static string? NormaliseFilter(string? filter) =>
        filter is null ? null : NormaliseLabel(filter) ?? string.Empty;

    public static string SourceId(DeviceKind kind, Guid userId, string? normalisedLabel) =>
        $"{kind.ToString().ToLowerInvariant()}_{userId}_{normalisedLabel ?? DefaultSuffix}";
}

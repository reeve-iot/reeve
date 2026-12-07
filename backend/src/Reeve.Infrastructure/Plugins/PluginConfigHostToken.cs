using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Plugins;

public static class PluginConfigHostFields
{
    public const string WriteRefusedCode = "settings.config-host-field";

    public static IReadOnlySet<string> ReadBy(IEnumerable<string>? hosts) =>
        PluginConfigHostToken.ParseAll(hosts)
            .Select(token => token.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Changed(
        IReadOnlySet<string> fields, IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string> written) =>
        fields
            .Where(field =>
            {
                var current = ValuesOf(stored, field).FirstOrDefault(value => value.Length > 0) ?? string.Empty;
                var next = ValuesOf(written, field);
                return next.Count == 0 ? current.Length > 0 : next.Any(value => !string.Equals(value, current, StringComparison.Ordinal));
            })
            .ToList();

    public static IReadOnlyList<string> Unconfirmed(
        IReadOnlySet<string> fields,
        IReadOnlyDictionary<string, string> result,
        IReadOnlyDictionary<string, string>? stored,
        IEnumerable<IReadOnlyDictionary<string, object?>> ownerAnswers)
    {
        var answers = ownerAnswers.ToList();
        bool Confirmed(string field, string value) =>
            (stored is not null && ValuesOf(stored, field).Any(storedValue => SameEntry(storedValue, value)))
            || answers.Any(step => step
                .Where(pair => string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
                .Any(pair => ConfigFlow.FlowAnswerValue.AsString(pair.Value) is { } entered && SameEntry(entered, value)));
        return fields
            .Where(field => ValuesOf(result, field).Any(value => value.Trim().Length > 0 && !Confirmed(field, value)))
            .ToList();
    }

    private static bool SameEntry(string entered, string value) =>
        string.Equals(entered.Trim(), value.Trim(), StringComparison.Ordinal);

    private static List<string> ValuesOf(IReadOnlyDictionary<string, string> config, string field) =>
        config
            .Where(pair => string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value ?? string.Empty)
            .ToList();
}

internal static class PluginHostPatterns
{
    public static IReadOnlyList<SsrfHostPattern> Of(PluginHostScope scope, ILogger? logger) =>
        scope.AllowAnyHost
            ? Array.Empty<SsrfHostPattern>()
            : scope.Tokens
                .Where(token => !PluginConfigHostToken.IsConfigToken(token) && !token.TrimStart().StartsWith('['))
                .Select(token => SsrfHostPattern.TryParse(token, logger))
                .OfType<SsrfHostPattern>()
                .Select(Canonical)
                .ToList();

    private static SsrfHostPattern Canonical(SsrfHostPattern pattern)
    {
        var labels = pattern.Labels.Length > 1 && pattern.Labels[^1].Length == 0 ? pattern.Labels[..^1] : pattern.Labels;
        return pattern with { Labels = labels.Select(label => label is "*" or "**" ? label : DnsHostName.Normalize(label)).ToArray() };
    }
}

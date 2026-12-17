using System.Globalization;

namespace Reeve.PluginHost.Grains.Envelope;

public static class ScopeKeys
{
    private const char Separator = '/';
    private const string SubjectFormat = "N";

    public static string Of(string pluginTypeId, Guid subjectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginTypeId);
        return pluginTypeId.ToLowerInvariant() + Separator + subjectId.ToString(SubjectFormat, CultureInfo.InvariantCulture);
    }

    public static (string PluginTypeId, Guid SubjectId) Parse(string key)
    {
        var cut = key.LastIndexOf(Separator);
        return cut > 0 && Guid.TryParseExact(key.AsSpan(cut + 1), SubjectFormat, out var subjectId)
            ? (key[..cut], subjectId)
            : throw new ArgumentException($"'{key}' is not the key of a scope.", nameof(key));
    }
}

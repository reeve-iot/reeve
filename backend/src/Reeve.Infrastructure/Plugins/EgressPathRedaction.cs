using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public enum HttpCallPathPolicy
{
    Redacted,

    Verbatim,
}

public static class EgressPathRedaction
{
    public static readonly HttpRequestOptionsKey<string> RecordedPathKey = new("Reeve.Egress.RecordedPath");

    private const int MaxTemplateLength = 200;
    private const int SecretLikeSegmentLength = 16;
    private const int SecretLikeWordLength = 24;
    private const string UrlFullTag = "url.full";
    private const string TemplatePunctuation = "-._~!$&'()*+,;=:@/%{}";

    private static readonly byte[] FingerprintKey = RandomNumberGenerator.GetBytes(32);

    public static string Redact(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (request.Options.TryGetValue(PluginHttpRequestOptions.PathTemplate, out var template)
            && !RepeatsSecretLikeSegment(template, path) && Sanitize(template) is { } named)
            return named;

        if (string.IsNullOrEmpty(path) || path == "/")
            return "/";

        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(FingerprintKey, Encoding.UTF8.GetBytes(path), mac);
        return $"/<redacted:{Convert.ToHexStringLower(mac[..4])}>";
    }

    public static void ApplyToSpan(Activity activity, HttpRequestMessage request)
    {
        if (request.RequestUri is { IsAbsoluteUri: true } uri
            && request.Options.TryGetValue(RecordedPathKey, out var recorded))
            activity.SetTag(UrlFullTag, $"{uri.Scheme}://{uri.Authority}{recorded}");
    }

    private static string? Sanitize(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
            return null;

        var end = template.IndexOfAny(['?', '#']);
        var text = end >= 0 ? template.AsSpan(0, end) : template.AsSpan();
        var builder = new StringBuilder(MaxTemplateLength);
        if (text.IsEmpty || text[0] != '/')
            builder.Append('/');
        foreach (var c in text)
        {
            if (builder.Length >= MaxTemplateLength)
                break;
            if (char.IsAsciiLetterOrDigit(c) || TemplatePunctuation.Contains(c))
                builder.Append(c);
        }
        return builder.ToString();
    }

    private static bool RepeatsSecretLikeSegment(string? template, string? path)
    {
        if (string.IsNullOrEmpty(template) || string.IsNullOrEmpty(path))
            return false;
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Length < SecretLikeSegmentLength
                || (segment.Length < SecretLikeWordLength && !segment.Any(char.IsAsciiDigit)))
                continue;
            if (template.Contains(segment, StringComparison.Ordinal)
                || template.Contains(Uri.UnescapeDataString(segment), StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

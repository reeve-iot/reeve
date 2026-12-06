namespace Reeve.Egress;

public static class GitLabRedirects
{
    internal const string GitLabProjectsApiPrefix = "/api/v4/projects/";

    public static bool StaysInProject(Uri from, Uri to) =>
        from.Scheme == Uri.UriSchemeHttps
        && to.Scheme == Uri.UriSchemeHttps
        && from.Host.Equals(to.Host, StringComparison.OrdinalIgnoreCase)
        && from.Port == to.Port
        && ProjectOfRequest(from) is { } source
        && ProjectOfRequest(to) is { } target
        && source.Equals(target, StringComparison.OrdinalIgnoreCase);

    internal static string? ApiProjectOf(Uri request)
    {
        if (!request.AbsolutePath.StartsWith(GitLabProjectsApiPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var afterPrefix = request.AbsolutePath[GitLabProjectsApiPrefix.Length..];
        var slash = afterPrefix.IndexOf('/');
        return Uri.UnescapeDataString(slash >= 0 ? afterPrefix[..slash] : afterPrefix);
    }

    private static string? ProjectOfRequest(Uri request)
    {
        if (HasDotSegment(request.AbsolutePath))
            return null;

        if (ApiProjectOf(request) is { } apiProject)
            return apiProject.Contains('/') ? apiProject : null;

        var segments = request.AbsolutePath.Trim('/').Split('/');
        var marker = Array.IndexOf(segments, "-");
        if (marker < 2 || segments[..marker].Any(segment => segment.Contains("%2F", StringComparison.OrdinalIgnoreCase)))
            return null;
        return Uri.UnescapeDataString(string.Join('/', segments[..marker]));
    }

    internal static bool HasDotSegment(string escapedPath) =>
        escapedPath.Split('/').Select(Uri.UnescapeDataString).Any(segment => segment is "." or "..");
}

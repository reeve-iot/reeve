using System.Text.RegularExpressions;

namespace Reeve.Domain.Entities;

public sealed partial record RepositoryCredentialHost
{
    private const int HttpsPort = 443;

    private const int HttpPort = 80;

    public static readonly IReadOnlySet<string> GitHubFamily = new HashSet<string>(StringComparer.Ordinal)
    {
        "github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com",
    };

    private RepositoryCredentialHost(string host, int port)
    {
        Host = host;
        Port = port;
    }

    public string Host { get; }

    public int Port { get; }

    public string Authority => Port == HttpsPort ? Host : $"{Host}:{Port}";

    public bool IsGitHubFamily => Port == HttpsPort && GitHubFamily.Contains(Host);

    public static RepositoryCredentialHost Parse(string? value) =>
        TryParse(value, out var host) ? host : throw new InvalidRepositoryCredentialHostException(value);

    public static bool TryParse(string? value, out RepositoryCredentialHost host)
    {
        host = null!;
        if (value is null || !Shape().IsMatch(value))
            return false;

        var trimmed = value.Trim(' ');
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        var defaultPort = HttpsPort;
        if (schemeEnd >= 0)
        {
            defaultPort = trimmed[..schemeEnd].Equals("http", StringComparison.OrdinalIgnoreCase) ? HttpPort : HttpsPort;
            trimmed = trimmed[(schemeEnd + 3)..].TrimEnd('/');
        }

        var colon = trimmed.IndexOf(':');
        var name = (colon < 0 ? trimmed : trimmed[..colon]).ToLowerInvariant();
        if (name.Length > 253)
            return false;
        var port = colon < 0 ? defaultPort : int.Parse(trimmed[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        host = new RepositoryCredentialHost(name, port == defaultPort ? HttpsPort : port);
        return true;
    }

    public static bool TryOfUrl(string? url, out RepositoryCredentialHost host)
    {
        host = null!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.HostNameType != UriHostNameType.Dns && uri.HostNameType != UriHostNameType.IPv4)
            return false;
        host = new RepositoryCredentialHost(uri.IdnHost.ToLowerInvariant(), uri.IsDefaultPort ? HttpsPort : uri.Port);
        return true;
    }

    public bool Covers(RepositoryCredentialHost repository) =>
        Authority == repository.Authority || (IsGitHubFamily && repository.IsGitHubFamily);

    [GeneratedRegex(Reeve.Contracts.RepositoryCredentialHostFormat.Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}

public sealed class InvalidRepositoryCredentialHostException(string? value)
    : DomainException(
        $"'{value}' is not a repository host. Give a host (gitlab.example.org), a host and port "
        + "(gitlab.example.org:8443) or an http(s) URL with no path (https://gitlab.example.org).")
{
    public const string Code = "credential_host_invalid";

    public string Reason => Code;
}

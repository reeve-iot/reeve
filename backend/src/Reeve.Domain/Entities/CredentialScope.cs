using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Reeve.Contracts.Validation;

namespace Reeve.Domain.Entities;

public sealed record CredentialScope
{
    private const int HttpsPort = 443;

    private static readonly Regex Format = new(CredentialScopeFormat.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> GitHubFamily = new(StringComparer.Ordinal)
    {
        "github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com",
    };

    private CredentialScope(string host, int? port)
    {
        Host = host;
        Port = port;
    }

    public string Host { get; }

    public int? Port { get; }

    public string Authority => Port is { } port ? $"{Host}:{port}" : Host;

    public override string ToString() => Authority;

    public static bool TryParse(string? value, [NotNullWhen(true)] out CredentialScope? scope)
    {
        scope = null;
        if (value is null || !Format.IsMatch(value))
            return false;

        var absolute = value.Contains("://", StringComparison.Ordinal) ? value : $"https://{value}";
        if (!Uri.TryCreate(absolute, UriKind.Absolute, out var uri))
            return false;

        scope = Of(uri);
        return true;
    }

    public static CredentialScope Parse(string value) =>
        TryParse(value, out var scope) ? scope : throw new InvalidCredentialScopeException(value);

    public static CredentialScope Of(Uri uri) =>
        new(uri.IdnHost.ToLowerInvariant(), uri.IsDefaultPort || uri.Port == HttpsPort ? null : uri.Port);

    public static string Describe(Uri destination) => $"{destination.Scheme}://{Of(destination).Authority}";

    public bool Authorizes(Uri destination) =>
        destination.IsAbsoluteUri
        && destination.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(destination.UserInfo)
        && Covers(Of(destination));

    private bool Covers(CredentialScope destination) =>
        Equals(destination)
        || (Port is null && destination.Port is null && GitHubFamily.Contains(Host) && GitHubFamily.Contains(destination.Host));
}

public sealed class InvalidCredentialScopeException(string value)
    : DomainException(
        $"'{value}' is not a credential host. Enter a host name, a host:port, or an https URL with no path, query or user name.")
{
    public const string ReasonCode = "credential_host_invalid";

    public string Reason => ReasonCode;

    public string Value { get; } = value;
}

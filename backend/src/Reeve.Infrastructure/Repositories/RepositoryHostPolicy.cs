using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Repositories;

public sealed class RepositoryHostPolicyOptions
{
    public const string SectionName = "Repositories";

    public string[] AllowedHosts { get; set; } = ["github.com", "gitlab.com", "raw.githubusercontent.com", "ghcr.io"];

    public string[] PlainHttpRegistries { get; set; } = [];
}

public sealed class RepositoryHostPolicy(IOptions<RepositoryHostPolicyOptions> options)
{
    private readonly HashSet<string> allowed = BuildSet(options.Value.AllowedHosts);
    private readonly HashSet<string> plainHttp = BuildPlainHttpSet(options.Value.PlainHttpRegistries);

    public bool IsAllowed(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && allowed.Contains(uri.Host);
    }

    public bool IsHostAllowed(string? host)
    {
        return !string.IsNullOrWhiteSpace(host) && allowed.Contains(host);
    }

    public bool IsFirstPartyEgressHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (allowed.Contains(host))
        {
            return true;
        }

        foreach (var registry in plainHttp)
        {
            var colon = registry.IndexOf(':', StringComparison.Ordinal);
            var registryHost = colon < 0 ? registry : registry[..colon];
            if (string.Equals(registryHost, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlySet<string> PlainHttpRegistries => plainHttp;

    public static string RefusalDetail(string? url) =>
        HostRefusalDetail(Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url ?? string.Empty);

    public static string HostRefusalDetail(string host) =>
        $"'{host}' is not on Repositories:AllowedHosts, the hosts Reeve reads repositories from. Add it there to use it.";

    private static HashSet<string> BuildSet(string[]? hosts)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hosts is not null)
        {
            foreach (var host in hosts)
            {
                if (!string.IsNullOrWhiteSpace(host)) set.Add(host.Trim());
            }
        }
        set.Add("github.com");
        set.Add("gitlab.com");
        set.Add("raw.githubusercontent.com");
        set.Add("ghcr.io");
        return set;
    }

    private static HashSet<string> BuildPlainHttpSet(string[]? registries)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (registries is not null)
        {
            foreach (var r in registries)
            {
                if (!string.IsNullOrWhiteSpace(r)) set.Add(r.Trim());
            }
        }
        return set;
    }
}

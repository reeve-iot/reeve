using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed record ExternalGatewayUrlVerdict
{
    public bool Ok => Errors.Count == 0;

    public IReadOnlyList<string> Errors { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string? NormalizedUrl { get; init; }

    public string? FirstError => Errors.Count > 0 ? Errors[0] : null;
}

public static class ExternalGatewayUrlValidation
{
    public static ExternalGatewayUrlVerdict Validate(string? externalGatewayUrl)
    {
        if (string.IsNullOrWhiteSpace(externalGatewayUrl))
        {
            return Refused(
                "externalGatewayUrl required before any artifact renders — set the externally-reachable base URL of " +
                "the Reeve backend/gateway (Workloads settings → manual.externalGatewayUrl).");
        }

        var trimmed = externalGatewayUrl.Trim();
        if (!WorkloadGatewayRoute.TryParseBase(trimmed, out var uri))
        {
            return Uri.TryCreate(trimmed, UriKind.Absolute, out _)
                ? Refused(
                    $"externalGatewayUrl '{trimmed}' has no host — it must be a full URL such as " +
                    "'wss://gateway.example.com' (scheme + host, no path — the /ws/workloads/{id} endpoint path is appended for you).")
                : Refused(
                    $"externalGatewayUrl '{trimmed}' is not a valid absolute URL — it must be a full URL such as " +
                    "'wss://gateway.example.com' (scheme + host, no path — the /ws/workloads/{id} endpoint path is appended for you) (scheme + host).");
        }

        var errors = new List<string>();
        if (ClusterInternal(uri) is { } reason)
        {
            errors.Add(reason);
        }

        var warnings = new List<string>();
        var isTls = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (!isTls)
        {
            warnings.Add(
                $"externalGatewayUrl '{trimmed}' uses a non-TLS scheme ('{uri.Scheme}://'). Rendered artifacts must " +
                "use 'wss://' / 'https://' for a real deployment — plain 'ws://' / 'http://' is acceptable only for " +
                "a local/lab setup.");
        }

        return new ExternalGatewayUrlVerdict { Errors = errors, Warnings = warnings, NormalizedUrl = uri.ToString() };
    }

    private static ExternalGatewayUrlVerdict Refused(string error) => new() { Errors = [error] };

    private static string? ClusterInternal(Uri url)
    {
        var host = url.Host;
        var isClusterInternal = host.Contains(".svc.", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".svc", StringComparison.OrdinalIgnoreCase);

        return isClusterInternal
            ? $"externalGatewayUrl '{url.OriginalString}' points at a cluster-internal Kubernetes Service address " +
              $"('{host}'). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve " +
              "cluster-internal '.svc' DNS — use the externally-reachable ingress/reverse-proxy URL instead " +
              "(typically the same https:// origin the Reeve UI/API already use)."
            : null;
    }
}

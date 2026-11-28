using System.Net;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public enum DockerGatewayUrlDisposition
{
    Ok = 0,

    Empty = 1,

    Loopback = 2,
}

public static class DockerGatewayUrlChecks
{
    public const string UrlCheckId = "docker-gateway-url";
    public const string LoopbackCheckId = "docker-gateway-url-loopback";

    public static PreflightCheck For(string? resolvedGatewayUrl) => Classify(resolvedGatewayUrl) switch
    {
        DockerGatewayUrlDisposition.Empty => PreflightCheck.Fail(
            UrlCheckId,
            PreflightSeverity.Error,
            "No workload gateway URL is configured — docker.gatewayUrl and manual.externalGatewayUrl are both "
                + "unset, so a docker-hosted sidecar has no backend session gateway to dial.",
            fixSnippet: "Set docker.gatewayUrl (or manual.externalGatewayUrl) to the backend's externally-reachable "
                + "ws(s):// gateway base URL, then re-run preflight."),
        DockerGatewayUrlDisposition.Loopback => PreflightCheck.Fail(
            LoopbackCheckId,
            PreflightSeverity.Warning,
            $"The resolved workload gateway URL '{resolvedGatewayUrl}' points at a loopback/wildcard host "
                + "(localhost / 127.0.0.0/8 / ::1 / 0.0.0.0), which is bound to the backend host only and is "
                + "invisible from inside the shared container network — a docker-hosted sidecar would run but "
                + "never reach Healthy.",
            fixSnippet: "Point docker.gatewayUrl at an address reachable from inside the shared workload network "
                + "(a routable host/IP or host.docker.internal — not 127.0.0.1/localhost), then re-run preflight."),
        _ => PreflightCheck.Pass(UrlCheckId, $"The workload gateway URL resolves to '{resolvedGatewayUrl}'."),
    };

    public static DockerGatewayUrlDisposition Classify(string? resolvedGatewayUrl)
    {
        if (string.IsNullOrWhiteSpace(resolvedGatewayUrl))
        {
            return DockerGatewayUrlDisposition.Empty;
        }

        if (!Uri.TryCreate(resolvedGatewayUrl.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return DockerGatewayUrlDisposition.Ok;
        }

        return IsLoopbackOrWildcard(uri.Host) ? DockerGatewayUrlDisposition.Loopback : DockerGatewayUrlDisposition.Ok;
    }

    private static bool IsLoopbackOrWildcard(string host)
    {
        var h = host.Trim().Trim('[', ']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(h, out var ip)
            && (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any));
    }
}

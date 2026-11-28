using System.Globalization;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class DockerGatewayPreflightChecks
{
    public const string ReachableCheckId = "docker-gateway-reachable";

    public static IReadOnlyList<PreflightCheck> For(string? resolvedGatewayUrl, bool hostNetwork)
    {
        var disposition = DockerGatewayUrlChecks.Classify(resolvedGatewayUrl);
        var urlCheck = DockerGatewayUrlChecks.For(resolvedGatewayUrl);
        if (disposition == DockerGatewayUrlDisposition.Empty)
        {
            return [urlCheck];
        }

        var url = resolvedGatewayUrl!.Trim();
        var gate = Gate(url, hostNetwork && disposition == DockerGatewayUrlDisposition.Loopback);
        var checks = new List<PreflightCheck>(2);
        if (disposition == DockerGatewayUrlDisposition.Loopback ? !hostNetwork : gate is not { Passed: false })
        {
            checks.Add(urlCheck);
        }

        if (gate is not null)
        {
            checks.Add(gate);
        }

        return checks;
    }

    private static PreflightCheck? Gate(string url, bool hostNetworkLoopback)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return InvalidGatewayUrl(url);
        }

        var port = uri.Port >= 0 ? uri.Port : DefaultPortForScheme(uri.Scheme);
        if (port <= 0)
        {
            return InvalidGatewayUrl(url);
        }

        if (!uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase))
        {
            return WrongGatewayScheme(url, uri.Scheme);
        }

        return hostNetworkLoopback ? HostNetworkLoopbackReachable(uri.Host, port) : null;
    }

    private static int DefaultPortForScheme(string scheme)
        => scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            ? 443
            : 80;

    private static PreflightCheck InvalidGatewayUrl(string url)
        => PreflightCheck.Fail(
            DockerGatewayUrlChecks.UrlCheckId,
            PreflightSeverity.Error,
            $"The resolved workload gateway URL '{url}' could not be parsed into a host:port to probe.",
            fixSnippet: "Set docker.gatewayUrl to a valid ws(s)://host[:port] gateway base URL, then re-run preflight.");

    private static PreflightCheck WrongGatewayScheme(string url, string scheme)
        => PreflightCheck.Fail(
            DockerGatewayUrlChecks.UrlCheckId,
            PreflightSeverity.Error,
            $"The resolved workload gateway URL '{url}' uses the '{scheme}://' scheme. The gateway is a "
                + "WEBSOCKET endpoint, so the sidecar cannot connect to it — and because the host and port are "
                + "usually correct, a reachability probe passes while the workload never leaves "
                + "PendingConfiguration.",
            fixSnippet: $"Use 'ws://' (or 'wss://' with TLS) instead of '{scheme}://' — the host, port and "
                + "path stay the same.");

    private static PreflightCheck HostNetworkLoopbackReachable(string host, int port)
        => PreflightCheck.Pass(
            ReachableCheckId,
            $"The workload session gateway ({host}:{port.ToString(CultureInfo.InvariantCulture)}) is reachable from this hostNetwork sidecar — it shares the "
                + "host's network namespace, so a loopback/host-local gateway (127.0.0.1 / localhost / ::1 / 0.0.0.0) "
                + "is dialable directly. The shared-bridge reachability probe is skipped because it runs from a "
                + "different (bridge) vantage that cannot reach the host loopback and would false-fail.",
            PreflightSeverity.Info);
}

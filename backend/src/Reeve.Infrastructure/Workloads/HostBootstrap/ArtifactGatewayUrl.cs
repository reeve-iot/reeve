namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class ArtifactGatewayUrl
{
    public const string ReverseProxyNote =
        "Reverse-proxy checklist: if the gateway is behind a reverse proxy, the proxy MUST forward the "
        + "WebSocket upgrade on the gateway path (Connection/Upgrade headers) and use a read timeout >= the workload "
        + "heartbeat interval (3 x heartbeatSeconds, floor 90s) so idle-but-live sessions are not dropped. The in-repo "
        + "frontend/nginx.conf `/hubs/` location is the reference pattern (Upgrade + Connection map + proxy_read_timeout); "
        + "Caddy/Traefik need no extra WebSocket config.";

    public const string NoHandAppliedProvider =
        "No registered provider leaves deployment to the operator, so there is no external gateway URL to "
        + "render artifacts against.";

    public static string? Normalize(string? externalGatewayUrl)
        => ExternalGatewayUrlValidation.Validate(externalGatewayUrl).NormalizedUrl;
}

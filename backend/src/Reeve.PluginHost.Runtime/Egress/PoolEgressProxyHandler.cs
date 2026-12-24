namespace Reeve.PluginHost.Egress;

internal sealed class PoolEgressProxyHandler(PoolEgressProxyAddress proxy) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        proxy.TryChoose()
            ? base.SendAsync(request, cancellationToken)
            : Task.FromException<HttpResponseMessage>(Unreachable());

    internal static HttpRequestException Unreachable() =>
        new(HttpRequestError.ProxyTunnelError, "No backend replica with an egress proxy is reachable; the request was not sent.");
}

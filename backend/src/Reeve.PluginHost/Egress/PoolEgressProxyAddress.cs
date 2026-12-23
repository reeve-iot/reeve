using System.Net;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal sealed class PoolEgressProxyAddress(PoolEgressSettings settings, Guid instanceId, IHostReplicas replicas) : IWebProxy
{
    private volatile Uri? last;

    public ICredentials? Credentials { get; set; } = new NetworkCredential(settings.Username, settings.Password);

    public string Text => (last ?? Current()) is { } address ? $"{address.Host}:{address.Port}" : "of no replica";

    public bool TryChoose()
    {
        if (Current() is not { } current)
        {
            return false;
        }

        last = current;
        return true;
    }

    public Uri GetProxy(Uri destination) =>
        Current() ?? last ?? throw new InvalidOperationException("The egress proxy was asked for before one was chosen.");

    public bool IsBypassed(Uri host) => false;

    private Uri? Current()
    {
        if (settings.ProxyHost.Length > 0)
        {
            return new UriBuilder("socks5", settings.ProxyHost, settings.ProxyPort).Uri;
        }

        return replicas.For(instanceId) is { EgressProxyAddress: { } address } ? new Uri($"socks5://{address}") : null;
    }
}

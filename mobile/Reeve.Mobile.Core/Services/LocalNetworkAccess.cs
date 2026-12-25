using System.Net;
using System.Net.Sockets;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class DnsHostAddressResolver : IHostAddressResolver
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken);
}

public sealed class LocalNetworkAccess(ILocalNetworkPermission permission, IHostAddressResolver resolver) : ILocalNetworkAccess
{
    private static readonly TimeSpan ResolveBudget = TimeSpan.FromSeconds(5);

    private static readonly IPNetwork[] LocalNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("fc00::/7"),
    ];

    public Task<bool> IsGrantedAsync() => permission.IsGrantedAsync();

    public async Task<bool> EnsureAsync(string baseUrl, CancellationToken cancellationToken)
    {
        if (await permission.IsGrantedAsync() || !await IsLocalAsync(baseUrl, cancellationToken))
        {
            return true;
        }

        return await permission.RequestAsync();
    }

    private async Task<bool> IsLocalAsync(string baseUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            return false;
        }

        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
        {
            return IsLocal(literal);
        }

        if (uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ResolveBudget);
        try
        {
            return (await resolver.ResolveAsync(uri.DnsSafeHost, budget.Token)).Any(IsLocal);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static bool IsLocal(IPAddress address)
    {
        var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return LocalNetworks.Any(network => network.Contains(candidate));
    }
}

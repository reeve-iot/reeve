using System.Net;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record PoolGateway(SiloAddress Silo, IPEndPoint Endpoint)
{
    public string Display => Endpoint.ToString();

    public Uri Uri => SiloAddress.New(Endpoint, Silo.Generation).ToGatewayUri();
}

public sealed record PoolBuildDifference(string Expected, string Actual);

public abstract record PoolRows
{
    private PoolRows()
    {
    }

    public sealed record Unread : PoolRows;

    public sealed record NoGateway : PoolRows;

    public sealed record Gateways(IReadOnlyList<PoolGateway> Items, PoolBuildDifference? Difference = null) : PoolRows;

    public sealed record Unreadable(string Reason) : PoolRows;

    public static PoolRows Judge(MembershipTableData table, string expectedBuild)
    {
        var active = table.Members
            .Select(member => member.Item1)
            .Where(entry => entry.Status == SiloStatus.Active && entry.ProxyPort > 0)
            .ToList();
        var other = active
            .Select(entry => PoolSiloName.BuildOf(entry.SiloName) ?? entry.SiloName)
            .Where(build => !string.Equals(build, expectedBuild, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        return active switch
        {
            [] => new NoGateway(),
            _ => new Gateways(
                [.. active.Select(entry => new PoolGateway(entry.SiloAddress, new IPEndPoint(entry.SiloAddress.Endpoint.Address, entry.ProxyPort)))],
                other is null ? null : new PoolBuildDifference(PoolBuild.Printable(expectedBuild), PoolBuild.Printable(other))),
        };
    }
}

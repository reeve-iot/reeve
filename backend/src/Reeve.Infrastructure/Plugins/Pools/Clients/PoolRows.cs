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

public abstract record PoolRows
{
    private PoolRows()
    {
    }

    public sealed record Unread : PoolRows;

    public sealed record NoGateway : PoolRows;

    public sealed record Gateways(IReadOnlyList<PoolGateway> Items) : PoolRows;

    public sealed record Mismatch(string Expected, string Actual) : PoolRows;

    public sealed record Unreadable(string Reason) : PoolRows;

    public static PoolRows Judge(MembershipTableData table, string expectedBuild)
    {
        var active = table.Members
            .Select(member => member.Item1)
            .Where(entry => entry.Status == SiloStatus.Active && entry.ProxyPort > 0)
            .ToList();
        var other = active.FirstOrDefault(entry => !string.Equals(PoolSiloName.BuildOf(entry.SiloName), expectedBuild, StringComparison.Ordinal));
        return (active, other) switch
        {
            ([], _) => new NoGateway(),
            (_, { } foreign) => new Mismatch(PoolBuild.Printable(expectedBuild), PoolBuild.Printable(PoolSiloName.BuildOf(foreign.SiloName) ?? foreign.SiloName)),
            _ => new Gateways([.. active.Select(entry => new PoolGateway(entry.SiloAddress, new IPEndPoint(entry.SiloAddress.Endpoint.Address, entry.ProxyPort)))]),
        };
    }
}

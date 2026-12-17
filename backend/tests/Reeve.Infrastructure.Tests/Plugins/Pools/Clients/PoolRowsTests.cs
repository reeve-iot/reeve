using System.Net;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolRowsTests
{
    private const string Build = "1.6.0+abc";

    private static MembershipTableData Table(params MembershipEntry[] entries) =>
        new([.. entries.Select(entry => Tuple.Create(entry, "etag"))], new TableVersion(1, "v"));

    private static MembershipEntry Silo(string address, int silo, int gateway, string build, SiloStatus status = SiloStatus.Active) => new()
    {
        SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Parse(address), silo), 1),
        ProxyPort = gateway,
        SiloName = PoolSiloName.Of(build),
        Status = status,
    };

    [Fact]
    public void A_pool_with_no_rows_has_no_gateway()
    {
        PoolRows.Judge(Table(), Build).Should().BeOfType<PoolRows.NoGateway>();
    }

    [Fact]
    public void The_active_silos_of_the_expected_build_are_the_gateways_at_their_gateway_port()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, Build), Silo("10.0.0.8", 11111, 30001, Build)), Build);

        var gateways = rows.Should().BeOfType<PoolRows.Gateways>().Which.Items;
        gateways.Select(gateway => gateway.Display).Should().BeEquivalentTo("10.0.0.7:30000", "10.0.0.8:30001");
        gateways.Single(gateway => gateway.Display == "10.0.0.7:30000").Uri.Should().Be(SiloAddress.New(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 30000), 1).ToGatewayUri());
    }

    [Fact]
    public void A_silo_that_is_not_active_is_not_a_gateway_and_does_not_count_for_the_build()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, "older", SiloStatus.Dead), Silo("10.0.0.8", 11111, 30001, "joining", SiloStatus.Joining)), Build);

        rows.Should().BeOfType<PoolRows.NoGateway>();
    }

    [Fact]
    public void An_active_silo_of_another_build_refuses_the_pool_and_names_both_builds()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, Build), Silo("10.0.0.8", 11111, 30001, "1.5.0+old")), Build);

        rows.Should().Be(new PoolRows.Mismatch(Build, "1.5.0+old"));
    }
}

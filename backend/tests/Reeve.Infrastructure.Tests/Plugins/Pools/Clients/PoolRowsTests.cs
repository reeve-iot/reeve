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
    public void Every_active_silo_is_a_gateway_whatever_its_build_and_the_other_build_is_named()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, Build), Silo("10.0.0.8", 11111, 30001, "1.5.0+old")), Build);

        var gateways = rows.Should().BeOfType<PoolRows.Gateways>().Which;
        gateways.Items.Select(gateway => gateway.Display).Should().BeEquivalentTo("10.0.0.7:30000", "10.0.0.8:30001");
        gateways.Difference.Should().Be(new PoolBuildDifference(Build, "1.5.0+old"));
    }

    [Fact]
    public void A_pool_whose_every_silo_runs_another_build_lists_them_all_and_names_the_difference()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, "1.5.0+old"), Silo("10.0.0.8", 11111, 30001, "1.5.0+old")), Build);

        var gateways = rows.Should().BeOfType<PoolRows.Gateways>().Which;
        gateways.Items.Should().HaveCount(2);
        gateways.Difference.Should().Be(new PoolBuildDifference(Build, "1.5.0+old"));
    }

    [Fact]
    public void Silos_of_the_expected_build_alone_name_no_difference()
    {
        var rows = PoolRows.Judge(Table(Silo("10.0.0.7", 11111, 30000, Build), Silo("10.0.0.8", 11111, 30001, Build)), Build);

        rows.Should().BeOfType<PoolRows.Gateways>().Which.Difference.Should().BeNull();
    }

    [Fact]
    public void With_several_other_builds_present_the_first_in_ordinal_order_is_named()
    {
        var rows = PoolRows.Judge(
            Table(Silo("10.0.0.7", 11111, 30000, "1.5.0+b"), Silo("10.0.0.8", 11111, 30001, Build), Silo("10.0.0.9", 11111, 30002, "1.4.0+z"), Silo("10.0.0.10", 11111, 30003, "1.5.0+a")),
            Build);

        rows.Should().BeOfType<PoolRows.Gateways>().Which.Difference.Should().Be(new PoolBuildDifference(Build, "1.4.0+z"));
    }
}

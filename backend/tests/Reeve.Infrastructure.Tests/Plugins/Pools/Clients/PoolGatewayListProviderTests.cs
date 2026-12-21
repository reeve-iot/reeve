using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolGatewayListProviderTests
{
    private const string Build = "1.6.0+abc";

    private readonly IPoolMembership membership = Substitute.For<IPoolMembership>();
    private readonly FakeTimeProvider clock = new();
    private readonly PoolClientView view;

    private readonly IPoolMembershipWatch watch = Substitute.For<IPoolMembershipWatch>();

    public PoolGatewayListProviderTests() => view = new PoolClientView("garage", clock, new RecordingLogger());

    private PoolGatewayListProvider Provider() => new("garage", membership, Build, view, watch, TimeSpan.FromSeconds(10));

    private static MembershipTableData Table(string build) => new(
        [Tuple.Create(new MembershipEntry
        {
            SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 11111), 1),
            ProxyPort = 30000,
            SiloName = PoolSiloName.Of(build),
            Status = SiloStatus.Active,
        }, "etag")],
        new TableVersion(1, "v"));

    [Fact]
    public async Task The_gateways_come_from_the_membership_of_the_pool_asked_by_its_id()
    {
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(Table(Build));

        var gateways = await Provider().GetGateways();

        gateways.Should().ContainSingle().Which.Should().Be(SiloAddress.New(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 30000), 1).ToGatewayUri());
        await membership.Received(1).ReadAllAsync("garage", Arg.Any<CancellationToken>());
        view.Status.State.Should().BeOfType<PoolClientState.Unreachable>().Which.Gateways.Should().Equal("10.0.0.7:30000");
    }

    [Fact]
    public async Task Every_successful_read_of_the_membership_is_reported_to_the_watch_and_a_failed_one_is_not()
    {
        var table = Table(Build);
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(table);
        await Provider().GetGateways();

        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns<Task<MembershipTableData>>(_ => throw new InvalidOperationException("database down"));
        var read = () => Provider().GetGateways();
        await read.Should().ThrowAsync<InvalidOperationException>();

        watch.Received(1).Observed("garage", table);
        watch.ReceivedCalls().Should().HaveCount(1);
    }

    [Fact]
    public async Task A_pool_of_another_build_lists_its_gateway_and_the_view_stays_unfaulted_for_ten_minutes()
    {
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(Table("1.5.0+old"));
        var link = new PoolClientLink(view);
        var provider = Provider();

        var gateways = await provider.GetGateways();
        link.Gateways(true);
        link.Started();
        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        await provider.GetGateways();

        gateways.Should().ContainSingle().Which.Should().Be(SiloAddress.New(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 30000), 1).ToGatewayUri());
        view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which.Fault.Should().BeNull();
    }

    [Fact]
    public async Task A_pool_of_another_build_is_named_by_the_view_once_it_has_lasted_more_than_ten_minutes()
    {
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(Table("1.5.0+old"));
        var link = new PoolClientLink(view);
        var provider = Provider();
        await provider.GetGateways();
        link.Gateways(true);
        link.Started();

        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await provider.GetGateways();

        var connected = view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which;
        connected.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
        connected.Builds.Should().BeOfType<PoolBuildSpread.LastingMismatch>().Which.Difference.Should().Be(new PoolBuildDifference(Build, "1.5.0+old"));
    }

    [Fact]
    public async Task A_membership_that_cannot_be_read_is_recorded_and_the_failure_goes_on_to_the_client()
    {
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns<Task<MembershipTableData>>(_ => throw new InvalidOperationException("database down"));

        var read = () => Provider().GetGateways();

        await read.Should().ThrowAsync<InvalidOperationException>();
        view.Status.State.Should().Be(new PoolClientState.Unreadable("database down"));
    }
}

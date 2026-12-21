using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientStateTests
{
    private static readonly PoolGateway[] None = [];

    private static readonly PoolBuildSpread Uniform = new PoolBuildSpread.Uniform();

    private static readonly PoolBuildDifference Difference = new("new", "old");

    private static readonly DateTimeOffset Seen = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_client_that_has_read_no_rows_yet_is_connecting_and_faultless()
    {
        var state = PoolClientState.Of(new PoolRows.Unread(), new PoolLink.Connecting(), null, Uniform);

        state.Should().BeOfType<PoolClientState.Connecting>();
        state.Fault.Should().BeNull();
    }

    [Fact]
    public void A_link_to_a_gateway_makes_the_client_connected_whatever_the_rows_say()
    {
        PoolClientState.Of(new PoolRows.NoGateway(), new PoolLink.Connected(), null, Uniform).Should().BeOfType<PoolClientState.Connected>();
        PoolClientState.Of(new PoolRows.Unreadable("down"), new PoolLink.Connected(), null, Uniform).Should().BeOfType<PoolClientState.Connected>();
    }

    [Fact]
    public void A_pool_beside_another_build_is_connected_and_faultless_while_the_mismatch_is_young()
    {
        var rows = new PoolRows.Gateways(None, Difference);

        var state = PoolClientState.Of(rows, new PoolLink.Connected(), null, new PoolBuildSpread.MixedSince(Seen, Difference));

        state.Should().BeOfType<PoolClientState.Connected>();
        state.Fault.Should().BeNull();
    }

    [Fact]
    public void A_lasting_mismatch_leaves_the_client_connected_and_carries_the_build_fault()
    {
        var rows = new PoolRows.Gateways(None, Difference);
        var spread = new PoolBuildSpread.LastingMismatch(Seen, Difference);

        var state = PoolClientState.Of(rows, new PoolLink.Connected(), null, spread);

        state.Should().Be(new PoolClientState.Connected { Builds = spread });
        state.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
        state.Describe().Should().Contain("old").And.Contain("new").And.Contain("10 minutes");
    }

    [Fact]
    public void A_lasting_mismatch_does_not_hide_a_gateway_that_cannot_be_reached()
    {
        var rows = new PoolRows.Gateways(None, Difference);

        var state = PoolClientState.Of(rows, new PoolLink.Connecting(), null, new PoolBuildSpread.LastingMismatch(Seen, Difference));

        state.Fault.Should().Be(PoolClientFaultKind.GatewayUnreachable);
    }

    [Fact]
    public void Rows_without_a_gateway_give_no_gateway_and_unlinked_gateways_give_unreachable()
    {
        PoolClientState.Of(new PoolRows.NoGateway(), new PoolLink.Connecting(), null, Uniform).Fault.Should().Be(PoolClientFaultKind.NoGateway);
        PoolClientState.Of(new PoolRows.Unreadable("down"), new PoolLink.Connecting(), null, Uniform).Fault.Should().Be(PoolClientFaultKind.MembershipUnreadable);
        PoolClientState.Of(new PoolRows.Gateways(None), new PoolLink.Connecting(), null, Uniform).Fault.Should().Be(PoolClientFaultKind.GatewayUnreachable);
    }

    [Fact]
    public void A_refused_certificate_is_its_own_fault_and_not_unreachable()
    {
        var state = PoolClientState.Of(new PoolRows.Gateways(None), new PoolLink.Connecting(), "StaleToken (subject pool:garage)", Uniform);

        state.Should().Be(new PoolClientState.Refused("StaleToken (subject pool:garage)"));
        state.Fault.Should().Be(PoolClientFaultKind.CertificateRefused);
    }

    [Fact]
    public void A_client_whose_start_ended_for_good_is_not_created_whatever_the_rows_say()
    {
        PoolClientState.Of(new PoolRows.NoGateway(), new PoolLink.Ended("boom"), null, Uniform).Should().Be(new PoolClientState.NotCreated("boom"));
    }
}

using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientStateTests
{
    private static readonly PoolGateway[] None = [];

    [Fact]
    public void A_client_that_has_read_no_rows_yet_is_connecting_and_faultless()
    {
        var state = PoolClientState.Of(new PoolRows.Unread(), new PoolLink.Connecting(), null);

        state.Should().BeOfType<PoolClientState.Connecting>();
        state.Fault.Should().BeNull();
    }

    [Fact]
    public void A_link_to_a_gateway_makes_the_client_connected_whatever_the_rows_say()
    {
        PoolClientState.Of(new PoolRows.NoGateway(), new PoolLink.Connected(), null).Should().BeOfType<PoolClientState.Connected>();
        PoolClientState.Of(new PoolRows.Unreadable("down"), new PoolLink.Connected(), null).Should().BeOfType<PoolClientState.Connected>();
    }

    [Fact]
    public void A_build_mismatch_in_the_rows_wins_over_a_link()
    {
        var state = PoolClientState.Of(new PoolRows.Mismatch("new", "old"), new PoolLink.Connected(), null);

        state.Should().Be(new PoolClientState.BuildMismatch("new", "old"));
        state.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
    }

    [Fact]
    public void Rows_without_a_gateway_give_no_gateway_and_unlinked_gateways_give_unreachable()
    {
        PoolClientState.Of(new PoolRows.NoGateway(), new PoolLink.Connecting(), null).Fault.Should().Be(PoolClientFaultKind.NoGateway);
        PoolClientState.Of(new PoolRows.Unreadable("down"), new PoolLink.Connecting(), null).Fault.Should().Be(PoolClientFaultKind.MembershipUnreadable);
        PoolClientState.Of(new PoolRows.Gateways(None), new PoolLink.Connecting(), null).Fault.Should().Be(PoolClientFaultKind.GatewayUnreachable);
    }

    [Fact]
    public void A_refused_certificate_is_its_own_fault_and_not_unreachable()
    {
        var state = PoolClientState.Of(new PoolRows.Gateways(None), new PoolLink.Connecting(), "StaleToken (subject pool:garage)");

        state.Should().Be(new PoolClientState.Refused("StaleToken (subject pool:garage)"));
        state.Fault.Should().Be(PoolClientFaultKind.CertificateRefused);
    }

    [Fact]
    public void A_client_whose_start_ended_for_good_is_not_created_whatever_the_rows_say()
    {
        PoolClientState.Of(new PoolRows.Mismatch("a", "b"), new PoolLink.Ended("boom"), null).Should().Be(new PoolClientState.NotCreated("boom"));
    }
}

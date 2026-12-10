using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class PendingHandshakesTests
{
    private static readonly IPAddress First = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress Second = IPAddress.Parse("192.0.2.2");

    [Fact]
    public void A_source_that_holds_all_of_its_places_is_refused_and_another_source_is_admitted()
    {
        var pending = new PendingHandshakes(listenerLimit: 10, sourceLimit: 3);
        for (var place = 0; place < 3; place++)
        {
            pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        }

        pending.TryTake(First).Should().Be(PendingAdmission.SourceFull);
        pending.TryTake(Second).Should().Be(PendingAdmission.Admitted);
    }

    [Fact]
    public void A_place_given_back_is_free_again_for_its_source_only()
    {
        var pending = new PendingHandshakes(listenerLimit: 10, sourceLimit: 1);
        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(First).Should().Be(PendingAdmission.SourceFull);

        pending.Release(First);

        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(First).Should().Be(PendingAdmission.SourceFull);
    }

    [Fact]
    public void The_listener_bound_refuses_a_source_that_holds_fewer_places_than_its_own_limit()
    {
        var pending = new PendingHandshakes(listenerLimit: 3, sourceLimit: 2);
        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(Second).Should().Be(PendingAdmission.Admitted);

        pending.TryTake(Second).Should().Be(PendingAdmission.ListenerFull);

        pending.Release(First);
        pending.TryTake(Second).Should().Be(PendingAdmission.Admitted);
    }

    [Fact]
    public void A_refused_connection_takes_no_place()
    {
        var pending = new PendingHandshakes(listenerLimit: 2, sourceLimit: 1);
        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(First).Should().Be(PendingAdmission.SourceFull);
        pending.TryTake(First).Should().Be(PendingAdmission.SourceFull);

        pending.Release(First);

        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);
        pending.TryTake(Second).Should().Be(PendingAdmission.Admitted);
    }

    [Fact]
    public void An_ipv4_address_and_its_mapped_form_are_one_source()
    {
        var pending = new PendingHandshakes(listenerLimit: 10, sourceLimit: 1);
        pending.TryTake(First).Should().Be(PendingAdmission.Admitted);

        pending.TryTake(First.MapToIPv6()).Should().Be(PendingAdmission.SourceFull);
    }

    [Fact]
    public void Addresses_of_one_ipv6_prefix_are_one_source()
    {
        var pending = new PendingHandshakes(listenerLimit: 10, sourceLimit: 1);
        pending.TryTake(IPAddress.Parse("2001:db8:0:1::1")).Should().Be(PendingAdmission.Admitted);

        pending.TryTake(IPAddress.Parse("2001:db8:0:1::2")).Should().Be(PendingAdmission.SourceFull);
        pending.TryTake(IPAddress.Parse("2001:db8:0:2::1")).Should().Be(PendingAdmission.Admitted);
    }
}

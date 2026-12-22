using System.Net;
using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAllowlistProviderTests
{
    [Fact]
    public void The_stored_allowlist_applies_as_it_changes()
    {
        var stored = new SettableConfigView<EgressAllowlistSnapshot>(EgressAllowlistSnapshot.Empty);
        var provider = new EgressAllowlistProvider(stored);
        var next = Allowing(IPAddress.Loopback);

        stored.Set(next);

        provider.Current.Should().BeSameAs(next);
    }

    [Fact]
    public void A_declared_allowlist_wins_over_the_stored_one()
    {
        var stored = new SettableConfigView<EgressAllowlistSnapshot>(Allowing(IPAddress.Loopback));
        var provider = new EgressAllowlistProvider(stored);
        var declared = Allowing(IPAddress.IPv6Loopback);

        provider.Install(declared);
        stored.Set(EgressAllowlistSnapshot.Empty);

        provider.Current.Should().BeSameAs(declared);
    }

    [Fact]
    public void Before_the_allowlist_is_loaded_no_request_is_judged()
    {
        var provider = new EgressAllowlistProvider(new SettableConfigView<EgressAllowlistSnapshot>());

        provider.Invoking(p => p.Current).Should().Throw<ConfigurationNotLoadedException>();
    }

    private static EgressAllowlistSnapshot Allowing(IPAddress address) => new([], [], new HashSet<IPAddress> { address });
}

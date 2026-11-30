using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAllowlistProviderTests
{
    [Fact]
    public void Before_the_first_install_nothing_is_allowed()
    {
        var provider = new EgressAllowlistProvider();

        provider.Current.Should().BeSameAs(EgressAllowlistSnapshot.Empty);
        provider.Current.AllowedHostPatterns.Should().BeEmpty();
    }

    [Fact]
    public void Install_replaces_the_snapshot_whole()
    {
        var provider = new EgressAllowlistProvider();
        var installed = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress>());

        provider.Install(installed);

        provider.Current.Should().BeSameAs(installed);
    }
}

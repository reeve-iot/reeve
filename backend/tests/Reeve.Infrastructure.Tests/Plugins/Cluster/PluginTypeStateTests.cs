using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginTypeStateTests
{
    private static PluginInstallation Install(string typeId, string version, DateTimeOffset at) =>
        new(Guid.NewGuid(), typeId, version, Guid.Empty, at);

    [Fact]
    public void The_most_recent_installation_of_a_type_is_its_entry_whatever_the_case_of_the_id()
    {
        var older = Install("acme.driver", "1.0.0", DateTimeOffset.UnixEpoch);
        var newer = Install("acme.driver", "2.0.0", DateTimeOffset.UnixEpoch.AddDays(1));

        var state = PluginTypeState.Build([older, newer]);

        var entry = state.Find("ACME.Driver")!;
        entry.InstalledVersion.Should().Be("2.0.0");
        entry.RepositoryId.Should().Be(newer.RepositoryId);
        state.Find("acme.other").Should().BeNull();
    }
}

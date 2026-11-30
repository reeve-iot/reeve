using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Household.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HomeConfigProviderTests
{
    private static readonly HomeConfig Unlocated = new("Home", null, null, 100, "Etc/UTC", null, null);

    [Fact]
    public void A_changed_home_completes_the_change_signal_a_reader_took_before_it()
    {
        var provider = new HomeConfigProvider();
        provider.Install(Unlocated);
        var changed = provider.Changed;

        provider.Install(Unlocated with { Latitude = 52.2297, Longitude = 21.0122 });

        changed.IsCompleted.Should().BeTrue();
        provider.Changed.IsCompleted.Should().BeFalse("a reader after the change waits for the next one");
    }

    [Fact]
    public void Installing_the_same_home_again_is_not_a_change()
    {
        var provider = new HomeConfigProvider();
        provider.Install(Unlocated);
        var changed = provider.Changed;

        provider.Install(Unlocated with { });

        changed.IsCompleted.Should().BeFalse();
        provider.Installed.IsCompleted.Should().BeTrue();
    }
}

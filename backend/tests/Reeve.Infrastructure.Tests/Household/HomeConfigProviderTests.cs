using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HomeConfigProviderTests
{
    private static readonly HomeConfig Unlocated = new("Home", null, null, 100, "Etc/UTC", null, null);

    [Fact]
    public void A_changed_home_completes_the_change_signal_a_reader_took_before_it()
    {
        var provider = HomeConfigs.Provider();
        provider.Install(Unlocated);
        var changed = provider.Changed;

        provider.Install(Unlocated with { Latitude = 52.2297, Longitude = 21.0122 });

        changed.IsCompleted.Should().BeTrue();
        provider.Changed.IsCompleted.Should().BeFalse("a reader after the change waits for the next one");
    }

    [Fact]
    public void Installing_the_same_home_again_is_not_a_change()
    {
        var provider = HomeConfigs.Provider();
        provider.Install(Unlocated);
        var changed = provider.Changed;

        provider.Install(Unlocated with { });

        changed.IsCompleted.Should().BeFalse();
        provider.Installed.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void The_stored_home_is_installed_once_it_is_loaded_and_again_when_it_changes()
    {
        var stored = new SettableConfigView<HomeConfig>();
        var provider = new HomeConfigProvider(stored, ManagedFeatureSet.None);
        provider.Installed.IsCompleted.Should().BeFalse();

        stored.Set(Unlocated);
        provider.Installed.IsCompletedSuccessfully.Should().BeTrue();
        var changed = provider.Changed;
        var moved = Unlocated with { TimeZoneId = "Europe/Warsaw" };
        stored.Set(moved);

        provider.Current.Should().BeSameAs(moved);
        changed.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void A_home_loaded_before_the_provider_is_built_is_installed_at_once() =>
        HomeConfigs.Provider(Unlocated).Current.Should().BeSameAs(Unlocated);

    [Fact]
    public void A_managed_home_ignores_the_stored_one()
    {
        var stored = new SettableConfigView<HomeConfig>(Unlocated);
        var provider = new HomeConfigProvider(stored, new ManagedFeatureSet([FeatureKeys.Home]));

        stored.Set(Unlocated with { Name = "Stored" });

        provider.Current.Should().BeNull();
        provider.Installed.IsCompleted.Should().BeFalse();
    }
}

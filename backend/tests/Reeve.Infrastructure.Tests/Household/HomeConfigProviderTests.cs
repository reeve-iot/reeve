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
    public void The_stored_home_is_installed_once_it_is_loaded_and_again_when_it_changes()
    {
        var stored = new SettableConfigView<HomeConfig>();
        var provider = new HomeConfigProvider(stored, ManagedFeatureSet.None);
        provider.Installed.IsCompleted.Should().BeFalse();

        stored.Set(Unlocated);
        provider.Installed.IsCompletedSuccessfully.Should().BeTrue();
        var moved = Unlocated with { TimeZoneId = "Europe/Warsaw" };
        stored.Set(moved);

        provider.Current.Should().BeSameAs(moved);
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

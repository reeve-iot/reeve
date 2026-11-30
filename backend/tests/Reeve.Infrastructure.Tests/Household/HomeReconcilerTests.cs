using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HomeReconcilerTests
{
    [Fact]
    public async Task An_accepted_install_replaces_the_home_the_readers_see()
    {
        var provider = new HomeConfigProvider();
        var reconciler = new HomeReconciler(null!, provider, ManagedFeatureSet.None);
        var state = Home("Europe/Warsaw");
        var generation = new FakeGenerationStore().Publish((HomeReconciler.Type, state));

        await reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None);

        provider.Current.Should().BeSameAs(state);
        provider.Installed.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task A_late_install_from_an_older_generation_is_refused()
    {
        var provider = new HomeConfigProvider();
        var reconciler = new HomeReconciler(null!, provider, ManagedFeatureSet.None);
        var generations = new FakeGenerationStore();
        var older = Home("Europe/Warsaw");
        var newer = Home("America/New_York");
        var olderGeneration = generations.Publish((HomeReconciler.Type, older));
        var newerGeneration = generations.Publish((HomeReconciler.Type, newer));

        await reconciler.ResultOf(newer).Deferred!(newerGeneration, CancellationToken.None);
        await reconciler.ResultOf(older).Deferred!(olderGeneration, CancellationToken.None);

        provider.Current.Should().BeSameAs(newer);
    }

    [Fact]
    public async Task A_managed_home_builds_without_reading_the_database_and_never_installs_the_stored_one()
    {
        var provider = new HomeConfigProvider();
        var reconciler = new HomeReconciler(null!, provider, new ManagedFeatureSet([FeatureKeys.Home]));

        var result = await reconciler.ReconcileAsync(null!, CancellationToken.None);

        result.State.Should().Be(HomeReconciler.Unset);
        result.Deferred.Should().BeNull();
        provider.Current.Should().BeNull();
    }

    private static HomeConfig Home(string timeZoneId) => new("Home", 52.2, 21.0, 100, timeZoneId, "pl-PL", "PLN");
}

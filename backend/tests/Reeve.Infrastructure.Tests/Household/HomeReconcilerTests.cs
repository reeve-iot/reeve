using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household.Reconciling;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HomeReconcilerTests
{
    [Fact]
    public async Task A_managed_home_builds_without_reading_the_database()
    {
        var reconciler = new HomeReconciler(null!, new ManagedFeatureSet([FeatureKeys.Home]));

        var result = await reconciler.ReconcileAsync(null!, CancellationToken.None);

        result.State.Should().Be(HomeConfigGroup.Unset);
    }
}

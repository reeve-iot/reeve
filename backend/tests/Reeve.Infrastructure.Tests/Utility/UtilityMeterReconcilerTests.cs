using System.Collections.Frozen;
using AwesomeAssertions;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityMeterReconcilerTests
{
    [Fact]
    public async Task Accepted_install_replaces_the_series()
    {
        var index = new DeltaUsageMeterIndex();
        var first = new UtilityMeterState(new[] { (Guid.NewGuid(), "first") }.ToFrozenSet());
        var second = new UtilityMeterState(new[] { (Guid.NewGuid(), "second") }.ToFrozenSet());
        var reconciler = new UtilityMeterReconciler(null!, index);
        var store = new FakeGenerationStore();
        var generation = store.Publish((UtilityMeterReconciler.Type, first));
        await reconciler.ResultOf(second).Deferred!(generation, CancellationToken.None);

        index.Series.Should().BeEquivalentTo(second.Series);
    }

    [Fact]
    public async Task Refused_install_keeps_the_installed_series()
    {
        var index = new DeltaUsageMeterIndex();
        var current = new UtilityMeterState(new[] { (Guid.NewGuid(), "current") }.ToFrozenSet());
        var newer = new UtilityMeterState(new[] { (Guid.NewGuid(), "newer") }.ToFrozenSet());
        index.Install(current);
        var reconciler = new UtilityMeterReconciler(null!, index);
        var store = new FakeGenerationStore();
        var generation = store.Publish((UtilityMeterReconciler.Type, current));
        store.Publish((UtilityMeterReconciler.Type, newer));
        await reconciler.ResultOf(newer).Deferred!(generation, CancellationToken.None);

        index.Series.Should().BeEquivalentTo(current.Series);
    }
}

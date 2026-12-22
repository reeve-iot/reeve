using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization.Reconciling;

public sealed class AccessReconcilerTests
{
    private static AccessReconciler Reconciler(DeviceAccessChangeSource changes) =>
        new(new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), changes);

    private static AccessRows NoRows() => new([], [], [], [], []);

    [Fact]
    public async Task Each_build_has_a_higher_version_than_the_last()
    {
        var reconciler = Reconciler(new DeviceAccessChangeSource());

        var first = await reconciler.BuildAsync(() => Task.FromResult(NoRows()));
        var second = await reconciler.BuildAsync(() => Task.FromResult(NoRows()));

        second.Version.Should().BeGreaterThan(first.Version);
    }

    [Fact]
    public void The_deferred_work_tells_access_subscribers()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var state = AccessState.Build(NoRows(), 1);
        var generation = new FakeGenerationStore().Publish((AccessReconciler.Type, state));

        reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        told.Should().Be(1);
    }

    [Fact]
    public void The_deferred_work_signals_even_when_a_newer_generation_superseded_it()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var store = new FakeGenerationStore();
        var older = AccessState.Build(NoRows(), 1);
        var generation = store.Publish((AccessReconciler.Type, older));
        store.Publish((AccessReconciler.Type, AccessState.Build(NoRows(), 2)));

        reconciler.ResultOf(older).Deferred!(generation, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        told.Should().Be(1);
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Reconciling;

public sealed class AutomationReconcilerTests
{
    private readonly AutomationTriggerReloader _reloader;
    private readonly AutomationReconciler _reconciler;

    public AutomationReconcilerTests()
    {
        _reloader = TestTriggerSync.Reloader();
        var services = new ServiceCollection().AddSingleton(_reloader).BuildServiceProvider();
        _reconciler = new AutomationReconciler(
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), services);
    }

    [Fact]
    public async Task The_deferred_work_wakes_both_local_lanes()
    {
        using var leader = _reloader.SubscribeSyncRequests();
        using var feedDriven = _reloader.SubscribeSyncRequests();
        var state = AutomationState.Build([], []);
        var generation = new FakeGenerationStore().Publish((AutomationReconciler.Type, state));

        await _reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None);

        leader.TryTake().Should().BeTrue();
        feedDriven.TryTake().Should().BeTrue();
    }

    [Fact]
    public async Task The_deferred_work_wakes_the_lanes_when_superseded()
    {
        using var lane = _reloader.SubscribeSyncRequests();
        var store = new FakeGenerationStore();
        var older = AutomationState.Build([], []);
        var generation = store.Publish((AutomationReconciler.Type, older));
        store.Publish((AutomationReconciler.Type, AutomationState.Build([], [])));

        await _reconciler.ResultOf(older).Deferred!(generation, generation.Superseded(AutomationReconciler.Type));

        generation.Superseded(AutomationReconciler.Type).IsCancellationRequested.Should().BeTrue();
        lane.TryTake().Should().BeTrue();
    }
}

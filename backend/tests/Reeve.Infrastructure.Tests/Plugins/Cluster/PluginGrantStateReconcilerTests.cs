using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGrantStateReconcilerTests
{
    private static (PluginGrantStateReconciler Reconciler, IPluginGrantConvergence Convergence) Reconciler(MatterBridgeStateSignal signal)
    {
        var convergence = Substitute.For<IPluginGrantConvergence>();
        convergence.RunAsync(Arg.Any<PluginConfig>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var services = new ServiceCollection().AddSingleton(signal).AddSingleton(convergence).BuildServiceProvider();
        var factory = new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>());
        return (new PluginGrantStateReconciler(factory, services), convergence);
    }

    [Fact]
    public async Task Every_grant_generation_asks_the_matter_owner_to_rebuild_and_runs_the_convergence()
    {
        var signal = new MatterBridgeStateSignal();
        var raised = 0;
        using var subscription = signal.Subscribe(() => raised++);
        var (reconciler, convergence) = Reconciler(signal);
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(7L);
        var first = reconciler.ResultOf(PluginGrantState.Build([], null));
        var second = reconciler.ResultOf(PluginGrantState.Build([], first.State as PluginGrantState));

        await first.Deferred!(generation, CancellationToken.None);
        await second.Deferred!(generation, CancellationToken.None);

        raised.Should().Be(2, "a grant generation that changed nothing still follows a state the gate may have been built before");
        await convergence.Received(2).RunAsync(Arg.Is<PluginConfig>(config => config.Number == 7L), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_matter_subscriber_cannot_skip_the_convergence()
    {
        var signal = new MatterBridgeStateSignal();
        using var subscription = signal.Subscribe(() => throw new InvalidOperationException("subscriber"));
        var (reconciler, convergence) = Reconciler(signal);
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(7L);

        var work = async () => await reconciler.ResultOf(PluginGrantState.Build([], null)).Deferred!(generation, CancellationToken.None);

        await work.Should().ThrowAsync<AggregateException>();
        await convergence.Received(1).RunAsync(Arg.Is<PluginConfig>(config => config.Number == 7L), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_convergence_and_a_failing_matter_subscriber_both_surface()
    {
        var signal = new MatterBridgeStateSignal();
        using var subscription = signal.Subscribe(() => throw new InvalidOperationException("subscriber"));
        var (reconciler, convergence) = Reconciler(signal);
        convergence.RunAsync(Arg.Any<PluginConfig>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new TimeoutException("convergence")));

        var work = async () => await reconciler.ResultOf(PluginGrantState.Build([], null)).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        var thrown = (await work.Should().ThrowAsync<AggregateException>()).Which;
        thrown.InnerExceptions.Select(e => e.GetType()).Should().BeEquivalentTo([typeof(InvalidOperationException), typeof(TimeoutException)]);
    }
}

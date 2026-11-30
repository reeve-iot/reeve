using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperGraphsTests
{
    [Fact]
    public void Memo_reuses_a_graph_for_the_same_state_pair()
    {
        var helperState = HelperState.Load([], []);
        var deviceState = DeviceState.Load([], 1, 0);
        var store = new FakeGenerationStore();
        var generation = store.Publish((HelperReconciler.Type, helperState), (DeviceReconciler.Type, deviceState));
        var graphs = new HelperGraphs(Substitute.For<IHelperEvaluationQueue>(), Substitute.For<ISystemClock>(), NullLogger<HelperGraphs>.Instance);

        graphs.Of(generation).Should().BeSameAs(graphs.Of(generation));
    }

    [Fact]
    public void Reading_the_same_generation_again_allocates_nothing()
    {
        var store = new FakeGenerationStore();
        var generation = store.Publish((HelperReconciler.Type, HelperState.Load([], [])), (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        var graphs = new HelperGraphs(Substitute.For<IHelperEvaluationQueue>(), Substitute.For<ISystemClock>(), NullLogger<HelperGraphs>.Instance);
        for (var i = 0; i < 1_000; i++) graphs.Of(generation);

        ThreadAllocations.During(10_000, () => graphs.Of(generation)).Should().Be(0);
    }

    [Fact]
    public void A_new_helper_or_device_state_builds_a_new_graph()
    {
        var store = new FakeGenerationStore();
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var graphs = new HelperGraphs(queue, Substitute.For<ISystemClock>(), NullLogger<HelperGraphs>.Instance);
        var helperState = HelperState.Load([], []);
        var deviceState = DeviceState.Load([], 1, 0);
        var first = store.Publish((HelperReconciler.Type, helperState), (DeviceReconciler.Type, deviceState));
        var original = graphs.Of(first);
        var next = store.Publish((DeviceReconciler.Type, DeviceState.Load([], 2, 0)));

        graphs.Of(next).Should().NotBeSameAs(original);
    }

    [Fact]
    public void Breaking_a_cycle_enqueues_each_surviving_member()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var previous = HelperState.Load(
            [new HelperRow(first, "first", null), new HelperRow(second, "second", null)],
            [(first, $"helper:{second}"), (second, $"helper:{first}")]);
        var current = HelperState.Load(
            [new HelperRow(first, "first", null), new HelperRow(second, "second", null)],
            [(first, $"helper:{second}")]);
        var devices = DeviceState.Load([], 1, 0);
        var store = new FakeGenerationStore();
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var graphs = new HelperGraphs(queue, Substitute.For<ISystemClock>(), NullLogger<HelperGraphs>.Instance);
        graphs.Of(store.Publish((HelperReconciler.Type, previous), (DeviceReconciler.Type, devices)));

        graphs.Of(store.Publish((HelperReconciler.Type, current)));

        queue.Received(1).Enqueue(Arg.Is<HelperEvaluationRequest>(request => request.HelperId == first && request.TriggerSource == "cycle-released"));
        queue.Received(1).Enqueue(Arg.Is<HelperEvaluationRequest>(request => request.HelperId == second && request.TriggerSource == "cycle-released"));
    }

    [Fact]
    public void A_cycle_is_logged_when_first_read_and_not_again_for_the_same_graph()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var cyclic = HelperState.Load(
            [new HelperRow(first, "first", null), new HelperRow(second, "second", null)],
            [(first, $"helper:{second}"), (second, $"helper:{first}")]);
        var store = new FakeGenerationStore();
        var generation = store.Publish((HelperReconciler.Type, cyclic), (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        var logger = Substitute.For<ILogger<HelperGraphs>>();
        var graphs = new HelperGraphs(Substitute.For<IHelperEvaluationQueue>(), Substitute.For<ISystemClock>(), logger);

        graphs.Of(generation);
        graphs.Of(generation);
        graphs.Of(store.Publish((DeviceReconciler.Type, DeviceState.Load([], 2, 0))));

        logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == "Log" && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning)
            .Should().Be(1);
    }

    [Fact]
    public void Skip_read_does_not_release_cycle_members_or_log()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var cyclic = HelperState.Load(
            [new HelperRow(first, "first", null), new HelperRow(second, "second", null)],
            [(first, $"helper:{second}"), (second, $"helper:{first}")]);
        var store = new FakeGenerationStore();
        var generation = store.Publish((HelperReconciler.Type, cyclic), (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var logger = Substitute.For<ILogger<HelperGraphs>>();
        var graphs = new HelperGraphs(queue, Substitute.For<ISystemClock>(), logger);

        graphs.OfForSkip(generation);

        queue.DidNotReceive().Enqueue(Arg.Any<HelperEvaluationRequest>());
        logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == "Log")
            .Should().Be(0);
    }
}

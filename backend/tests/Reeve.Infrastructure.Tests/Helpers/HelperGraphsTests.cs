using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperGraphsTests
{
    private readonly FakeConfigView<HelperState> helpers = new(HelperState.Load([], []));
    private readonly FakeConfigView<DeviceState> devices = new(DeviceState.Load([]));
    private readonly RecordingHelperRequests requests = new();
    private readonly ILogger<HelperGraphs> logger = Substitute.For<ILogger<HelperGraphs>>();
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();

    private HelperGraphs Graphs() => new(helpers, devices, requests, logger);

    private HelperState Cyclic() => HelperTestGraphs.StateOf(
        (first, "first", [$"helper:{second}"]), (second, "second", [$"helper:{first}"]));

    [Fact]
    public void The_same_states_answer_the_same_graph_without_allocating()
    {
        var graphs = Graphs();
        var graph = graphs.TryGet();
        for (var i = 0; i < 1_000; i++) graphs.TryGet();

        ThreadAllocations.During(10_000, () => graphs.TryGet()).Should().Be(0);
        graphs.TryGet().Should().NotBeNull().And.BeSameAs(graph);
    }

    [Fact]
    public void A_changed_helper_state_builds_a_new_graph()
    {
        var graphs = Graphs();
        graphs.TryGet()!.ContainsHelper(first).Should().BeFalse();

        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [])));

        graphs.TryGet()!.ContainsHelper(first).Should().BeTrue();
    }

    [Fact]
    public void A_changed_device_state_builds_a_new_graph()
    {
        var device = Guid.NewGuid();
        var graphs = Graphs();
        graphs.TryGet()!.DeviceNameOf(device).Should().BeNull();

        devices.Publish(DeviceState.Load([new DeviceRow(device, "kitchen", "Light", null, [])]));

        graphs.TryGet()!.DeviceNameOf(device).Should().Be("kitchen");
    }

    [Fact]
    public void Breaking_a_cycle_evaluates_each_surviving_member()
    {
        helpers.Publish(Cyclic());
        var graphs = Graphs();
        graphs.TryGet();

        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [$"helper:{second}"]), (second, "second", [])));
        graphs.TryGet();

        requests.Requested.Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public void A_cycle_is_logged_when_first_read_and_not_again_while_it_stays()
    {
        helpers.Publish(Cyclic());
        var graphs = Graphs();

        graphs.TryGet();
        graphs.TryGet();
        devices.Publish(DeviceState.Load([]));
        graphs.TryGet();

        logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == "Log" && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning)
            .Should().Be(1);
    }
}

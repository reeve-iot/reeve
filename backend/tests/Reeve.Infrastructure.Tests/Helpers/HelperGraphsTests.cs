using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Domain.Entities;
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
        (first, "first", [$"helper:{second:N}"]), (second, "second", [$"helper:{first:N}"]));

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
        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [$"device:{device:N}:light:isOn"])));
        var graphs = Graphs();
        graphs.TryGet()!.DependentsOfDevice(device).Should().BeEmpty();

        devices.Publish(DeviceState.Load([new DeviceRow(device, "kitchen", "Light", null, [])]));

        graphs.TryGet()!.DependentsOfDevice(device).Should().Equal(first);
    }

    [Fact]
    public void A_changed_expression_requests_that_helper_after_the_reload()
    {
        static HelperState State(Guid changed, Guid kept, string body) => HelperState.Load(
            [new HelperRow(changed, "changed", null, body), new HelperRow(kept, "kept", null, "1")], []);
        helpers.Publish(State(first, second, "1"));
        _ = Graphs();

        helpers.Publish(State(first, second, "2"));

        requests.Requested.Should().Equal(first);
    }

    [Theory]
    [InlineData(HelperType.Counter, null)]
    [InlineData(HelperType.Number, "Int")]
    public void A_changed_type_requests_that_helper_after_the_reload(HelperType type, string? resultType)
    {
        var before = new HelperRow(first, "changed", null, Type: HelperType.Number);
        var kept = new HelperRow(second, "kept", null, Type: HelperType.Number);
        helpers.Publish(HelperState.Load([before, kept], []));
        _ = Graphs();

        helpers.Publish(HelperState.Load([before with { Type = type, ResultType = resultType }, kept], []));

        requests.Requested.Should().Equal(first);
    }

    [Fact]
    public void Breaking_a_cycle_evaluates_each_surviving_member()
    {
        helpers.Publish(Cyclic());
        var graphs = Graphs();
        graphs.TryGet();

        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [$"helper:{second:N}"]), (second, "second", [])));
        graphs.TryGet();

        requests.Requested.Should().BeEquivalentTo([first, second]);
    }

    [Theory]
    [InlineData("helper:second", "helper:first")]
    [InlineData("helper:{second}", "helper:{first}")]
    [InlineData("helper:second", "helper:{first}")]
    public void A_cycle_is_found_by_name_by_id_and_mixed(string firstReads, string secondReads)
    {
        helpers.Publish(HelperTestGraphs.StateOf(
            (first, "first", [WithIds(firstReads)]), (second, "second", [WithIds(secondReads)])));

        var graph = Graphs().TryGet()!;

        graph.IsCycleMember(first).Should().BeTrue();
        graph.IsCycleMember(second).Should().BeTrue();
    }

    [Fact]
    public void A_cycle_through_helpers_of_a_device_is_found()
    {
        var device = Guid.NewGuid();
        devices.Publish(Devices(Device(device, "kitchen")));
        helpers.Publish(HelperState.Load(
            [new HelperRow(first, "first", device), new HelperRow(second, "second", device)],
            [(first, WithIds("helper:{second}")), (second, WithIds("helper:{first}"))]));

        var graph = Graphs().TryGet()!;

        graph.IsCycleMember(first).Should().BeTrue();
        graph.IsCycleMember(second).Should().BeTrue();
    }

    [Theory]
    [InlineData("helper:first")]
    [InlineData("helper:{first}")]
    public void A_helper_reading_itself_is_a_cycle(string reads)
    {
        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [WithIds(reads)])));

        Graphs().TryGet()!.IsCycleMember(first).Should().BeTrue();
    }

    private string WithIds(string key) =>
        key.Replace("{first}", first.ToString("N")).Replace("{second}", second.ToString("N"));

    [Fact]
    public void A_renamed_device_requests_nobody()
    {
        var device = Guid.NewGuid();
        Reading(device);
        devices.Publish(Devices(Device(device, "kitchen")));
        _ = Graphs();

        devices.Publish(Devices(Device(device, "scullery")));

        requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public void A_retired_device_requests_the_helpers_that_read_it()
    {
        var device = Guid.NewGuid();
        Reading(device);
        devices.Publish(Devices(Device(device, "kitchen")));
        _ = Graphs();

        devices.Publish(Devices(Device(device, "kitchen", DateTimeOffset.UnixEpoch)));

        requests.Requested.Should().Equal(first);
    }

    [Fact]
    public void A_removed_device_requests_the_helpers_that_read_it()
    {
        var device = Guid.NewGuid();
        Reading(device);
        devices.Publish(Devices(Device(device, "kitchen")));
        _ = Graphs();

        devices.Publish(Devices());

        requests.Requested.Should().Equal(first);
    }

    [Fact]
    public void A_change_to_a_device_no_helper_reads_requests_nobody()
    {
        var device = Guid.NewGuid();
        var other = Guid.NewGuid();
        Reading(device);
        devices.Publish(Devices(Device(device, "kitchen"), Device(other, "pantry")));
        _ = Graphs();

        devices.Publish(Devices(Device(device, "kitchen")));

        requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public void The_first_graph_requests_nobody()
    {
        var device = Guid.NewGuid();
        Reading(device);
        var loading = new FakeConfigView<DeviceState>();
        _ = new HelperGraphs(helpers, loading, requests, logger);

        loading.Publish(Devices(Device(device, "kitchen")));

        requests.Requested.Should().BeEmpty();
    }

    private void Reading(Guid device) =>
        helpers.Publish(HelperTestGraphs.StateOf((first, "first", [$"deviceRaw:{device:N}"])));

    private static DeviceState Devices(params DeviceRow[] rows) => DeviceState.Load(rows);

    private static DeviceRow Device(Guid id, string name, DateTimeOffset? retiredAt = null) =>
        new(id, name, "Light", retiredAt, []);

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

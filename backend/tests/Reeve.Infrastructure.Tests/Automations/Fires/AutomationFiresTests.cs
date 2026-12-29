using System.Diagnostics;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using ReeveWorkflow.Core.Execution;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Fires;

public sealed class AutomationFiresTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_fire_passes_interval_owner_wake_and_start_in_this_order()
    {
        await using var rig = new AutomationFiresRig();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with
        {
            Payload = new Dictionary<string, object?> { ["zone"] = "porch" },
            FiringDeviceId = Guid.NewGuid(),
            Interval = new FireInterval("person:porch", TimeSpan.FromMinutes(5)),
        };

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);

        rig.Steps.Should().Equal("interval", "owner", "wake", "start");
        rig.Marks.Asked.Should().Equal((fire.TriggerId, "person:porch", TimeSpan.FromMinutes(5)));
        var start = rig.Starts.Asked.Should().ContainSingle().Subject;
        start.Should().BeEquivalentTo(new AutomationRunStart(
            await rig.WorkflowOfAsync(fire.AutomationId), fire.AutomationId, fire.TriggerId, AutomationFiresRig.Occurred,
            fire.Payload, """{"Room":"hall"}""", RecordLogEntries: false, DroppedKeys: null));
    }

    [Fact]
    public async Task A_fire_the_projection_agrees_with_starts_its_run_while_the_database_is_away()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        await rig.ProjectAsync();
        rig.DatabaseAway = true;

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);

        rig.Starts.Asked.Should().ContainSingle().Which.AutomationId.Should().Be(fire.AutomationId);
    }

    [Fact]
    public async Task An_automation_the_projection_does_not_know_yet_starts_from_its_row()
    {
        await using var rig = new AutomationFiresRig();
        await rig.ProjectAsync();
        var fire = await rig.AutomationAsync();

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
    }

    [Fact]
    public async Task An_automation_the_projection_still_has_switched_off_starts_from_its_row()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync(enabled: false);
        await rig.ProjectAsync();
        await rig.SwitchAsync(fire.AutomationId, enabled: true);

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
    }

    [Fact]
    public async Task A_trigger_the_projection_holds_with_another_configuration_starts_from_its_row()
    {
        await using var rig = new AutomationFiresRig();
        var before = await rig.AutomationAsync();
        await rig.ProjectAsync();
        var fire = await rig.ReconfigureAsync(before, """{"toValue":"true"}""");

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
    }

    [Fact]
    public async Task A_fire_the_projection_does_not_agree_with_is_refused_when_the_row_disagrees_too()
    {
        await using var rig = new AutomationFiresRig();
        var off = await rig.AutomationAsync(enabled: false);
        await rig.ProjectAsync();
        var changed = await rig.AutomationAsync();

        (await rig.Fires.FireAsync(off, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        (await rig.Fires.FireAsync(changed with { ConfigurationJson = """{"toValue":"old"}""" }, CancellationToken.None))
            .Should().Be(AutomationFireResult.NotStarted);

        rig.Starts.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_match_mode_of_the_projection_holds_an_all_match_automation_back()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync(alsoNeedsAnEvent: true);
        await rig.ProjectAsync();
        rig.DatabaseAway = true;

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);

        rig.Starts.Asked.Should().BeEmpty();
        rig.Steps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fire_within_the_minimum_interval_ends_before_anything_else()
    {
        await using var rig = new AutomationFiresRig();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with { Interval = new FireInterval("motion", TimeSpan.FromMinutes(1)) };
        rig.Marks.IntervalIsFree = false;

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);

        rig.Steps.Should().Equal("interval");
    }

    [Fact]
    public async Task A_device_hidden_from_the_workflow_owner_wakes_and_starts_nothing_and_is_logged_once_until_it_is_visible_again()
    {
        await using var rig = new AutomationFiresRig();
        var device = Guid.NewGuid();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with { FiringDeviceId = device };
        var owner = await rig.OwnerOfAsync(fire.AutomationId);
        rig.Owners.Hide(owner, device);

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        rig.Steps.Should().Equal("owner", "owner");
        rig.Log.At(LogLevel.Information).Should().ContainSingle();

        rig.Owners.Show(owner, device);
        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
        rig.Owners.Hide(owner, device);
        await rig.Fires.FireAsync(fire, CancellationToken.None);
        rig.Log.At(LogLevel.Information).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_owner_lookup_that_fails_wakes_and_starts_nothing_and_names_no_hidden_device()
    {
        await using var rig = new AutomationFiresRig();
        var device = Guid.NewGuid();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with { FiringDeviceId = device };
        rig.Owners.FailLookup(await rig.OwnerOfAsync(fire.AutomationId), device);

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);

        rig.Steps.Should().Equal("owner");
        rig.Log.At(LogLevel.Information).Should().BeEmpty();
    }

    [Fact]
    public async Task Waiting_runs_are_woken_although_the_gate_refuses_the_start()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync(triggerId: rig.WaitedForTrigger, alsoNeedsAnEvent: true);

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);

        rig.Waker.Wakes.Should().ContainSingle().Which.RunId.Should().Be(rig.WaitingRun);
        rig.Starts.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disabled_automation_and_an_unknown_one_start_and_wake_nothing()
    {
        await using var rig = new AutomationFiresRig();
        var disabled = await rig.AutomationAsync(triggerId: rig.WaitedForTrigger, enabled: false);

        (await rig.Fires.FireAsync(disabled, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        (await rig.Fires.FireAsync(disabled with { AutomationId = Guid.NewGuid(), FiringDeviceId = Guid.NewGuid() }, CancellationToken.None))
            .Should().Be(AutomationFireResult.NotStarted);

        rig.Steps.Should().BeEmpty();
    }

    [Fact]
    public async Task The_wake_carries_the_payload_and_the_time_of_the_occurrence()
    {
        await using var rig = new AutomationFiresRig();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with
        {
            Payload = new Dictionary<string, object?> { ["zone"] = "porch" },
        };

        await rig.Fires.FireAsync(fire, CancellationToken.None);

        var data = rig.Waker.Wakes.Should().ContainSingle().Which.Payload!["triggerData"].Should().BeOfType<JsonObject>().Subject;
        data["zone"]!.GetValue<string>().Should().Be("porch");
        data[TriggerEnvelope.IdKey]!.GetValue<string>().Should().Be(fire.TriggerId.ToString());
        DateTimeOffset.Parse(data[TriggerEnvelope.FiredAtKey]!.GetValue<string>()).Should().Be(AutomationFiresRig.Occurred);
    }

    [Fact]
    public async Task A_payload_key_over_the_bound_is_left_out_and_named_in_the_woken_run_and_in_the_start()
    {
        await using var rig = new AutomationFiresRig();
        var fire = (await rig.AutomationAsync(triggerId: rig.WaitedForTrigger)) with
        {
            Payload = new Dictionary<string, object?> { ["zone"] = "porch", ["image"] = new string('x', 5_000) },
        };

        await rig.Fires.FireAsync(fire, CancellationToken.None);

        var start = rig.Starts.Asked.Should().ContainSingle().Subject;
        start.Payload!.Keys.Should().Equal("zone");
        start.DroppedKeys.Should().Contain("image");
        var note = (await rig.NotesAsync()).Should().ContainSingle().Subject;
        note.ExecutionLogId.Should().Be(rig.WaitingRun);
        note.Message.Should().Contain("image");
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("image");
    }

    [Fact]
    public async Task A_failed_wake_does_not_stop_the_start()
    {
        await using var rig = new AutomationFiresRig();
        rig.Waker.Failure = new InvalidOperationException("the parked runs could not be read");
        var fire = await rig.AutomationAsync();

        (await rig.Fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should()
            .Contain(fire.TriggerId.ToString()).And.Contain("a run it did not reach did not get this fire");
    }

    [Fact]
    public async Task An_exception_of_the_start_reaches_the_caller()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        rig.Starts.Failure = new TimeoutException("the run could not be stored");

        var act = () => rig.Fires.FireAsync(fire, CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(rig.Starts.Failure);
    }

    [Fact]
    public async Task A_database_that_is_away_reaches_the_caller_and_starts_nothing()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync(triggerId: rig.WaitedForTrigger);
        rig.DatabaseAway = true;

        var act = () => rig.Fires.FireAsync(fire, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the database is away");
        rig.Steps.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AutomationFireResult.Started)]
    [InlineData(AutomationFireResult.Queued)]
    [InlineData(AutomationFireResult.NotStarted)]
    public async Task The_result_is_the_answer_of_the_start(AutomationFireResult answer)
    {
        await using var rig = new AutomationFiresRig();
        rig.Starts.Answer = answer;

        (await rig.Fires.FireAsync(await rig.AutomationAsync(), CancellationToken.None)).Should().Be(answer);
    }

    [Fact]
    public async Task Queued_fires_of_one_automation_start_in_order_while_another_automation_is_held_up()
    {
        await using var rig = new AutomationFiresRig();
        var slow = await rig.AutomationAsync();
        var fire = await rig.AutomationAsync(OnAnotherQueueThan(slow.AutomationId));
        var held = rig.Starts.Held[slow.AutomationId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Fires.StartAsync(CancellationToken.None);

        rig.Fires.Enqueue(slow);
        await Spin.UntilAsync(() => rig.Starts.Asked.Count == 1, Patience);
        rig.Fires.Enqueue(slow with { OccurredAtUtc = slow.OccurredAtUtc.AddSeconds(1) });
        for (var second = 0; second < 20; second++)
            rig.Fires.Enqueue(fire with { OccurredAtUtc = fire.OccurredAtUtc.AddSeconds(second) });
        await Spin.UntilAsync(() => StartsOf(fire).Length == 20, Patience);

        StartsOf(fire).Should().Equal(Enumerable.Range(0, 20).Select(second => fire.OccurredAtUtc.AddSeconds(second)));
        StartsOf(slow).Should().ContainSingle("the second fire waits for the decision about the first");

        held.SetResult();
        await rig.Fires.StopAsync(CancellationToken.None).WaitAsync(Patience);
        StartsOf(slow).Should().Equal(slow.OccurredAtUtc, slow.OccurredAtUtc.AddSeconds(1));

        DateTimeOffset[] StartsOf(AutomationFire of) =>
            [.. rig.Starts.Asked.Where(start => start.AutomationId == of.AutomationId).Select(start => start.OccurredAtUtc)];
    }

    [Fact]
    public async Task A_queued_fire_whose_start_fails_is_logged_and_the_next_one_starts()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        rig.Starts.Failure = new TimeoutException("the run could not be stored");
        await rig.Fires.StartAsync(CancellationToken.None);

        rig.Fires.Enqueue(fire);
        rig.Fires.Enqueue(fire);
        await rig.Fires.StopAsync(CancellationToken.None).WaitAsync(Patience);

        rig.Starts.Asked.Should().HaveCount(2);
        rig.Log.At(LogLevel.Error).Should().HaveCount(2).And.OnlyContain(line => line.Contains(fire.AutomationId.ToString()));
        rig.Drops(DomainMetrics.TriggerRunDropReason.ShuttingDown).Should().Be(0);
    }

    [Fact]
    public async Task A_queued_fire_continues_the_trace_of_the_report_that_caused_it()
    {
        using var source = new ActivitySource("AutomationFiresTests");
        var fired = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        ActivityTraceId trace = default;
        using var listener = new ActivityListener
        {
            ShouldListenTo = listened => listened.Name == source.Name || listened.Name == WorkflowTelemetryNames.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "trigger.fire" && activity.TraceId == trace) fired.TrySetResult(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();

        ActivitySpanId report;
        using (var activity = source.StartActivity("report")!)
        {
            trace = activity.TraceId;
            report = activity.SpanId;
            rig.Fires.Enqueue(fire);
        }

        await rig.Fires.StartAsync(CancellationToken.None);

        (await fired.Task.WaitAsync(Patience)).ParentSpanId.Should().Be(report);
        await rig.Fires.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_full_queue_drops_counts_and_warns_once_per_hundred()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        for (var i = 0; i < AutomationFires.QueueCapacity; i++)
            rig.Fires.Enqueue(fire);
        rig.Drops(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(0);

        for (var i = 0; i < 101; i++)
            rig.Fires.Enqueue(fire);

        rig.Drops(DomainMetrics.TriggerRunDropReason.QueueFull).Should().Be(101);
        rig.Log.At(LogLevel.Warning).Should().HaveCount(2);
    }

    [Fact]
    public async Task Stopping_starts_what_is_waiting_and_drops_what_comes_later()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        for (var i = 0; i < 50; i++)
            rig.Fires.Enqueue(fire);
        await rig.Fires.StartAsync(CancellationToken.None);

        await rig.Fires.StopAsync(CancellationToken.None).WaitAsync(Patience);

        rig.Starts.Asked.Should().HaveCount(50);
        rig.Log.At(LogLevel.Warning).Should().BeEmpty();
        rig.Fires.Enqueue(fire);
        rig.Drops(DomainMetrics.TriggerRunDropReason.ShuttingDown).Should().Be(1);
    }

    [Fact]
    public async Task Fires_left_when_the_shutdown_time_ends_are_counted_and_named_in_one_line()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        rig.Starts.Held[fire.AutomationId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Fires.StartAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
            rig.Fires.Enqueue(fire);
        await Spin.UntilAsync(() => rig.Starts.Asked.Count == 1, Patience);

        await rig.Fires.StopAsync(new CancellationToken(canceled: true)).WaitAsync(Patience);

        rig.Drops(DomainMetrics.TriggerRunDropReason.ShuttingDown).Should().Be(3);
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("3");
    }

    [Fact]
    public async Task Fires_refused_because_the_host_is_stopping_are_counted_as_left_and_not_as_errors()
    {
        await using var rig = new AutomationFiresRig();
        var fire = await rig.AutomationAsync();
        rig.Starts.Failure = new InvalidOperationException("this replica is stopping");
        rig.Fires.Enqueue(fire);
        rig.Fires.Enqueue(fire);
        rig.AnnounceStop();
        await rig.Fires.StartAsync(CancellationToken.None);

        await rig.Fires.StopAsync(CancellationToken.None).WaitAsync(Patience);

        rig.Drops(DomainMetrics.TriggerRunDropReason.ShuttingDown).Should().Be(2);
        rig.Log.At(LogLevel.Error).Should().BeEmpty();
    }

    private static Guid OnAnotherQueueThan(Guid automationId)
    {
        while (true)
        {
            var candidate = Guid.NewGuid();
            if (AutomationFires.QueueOf(candidate) != AutomationFires.QueueOf(automationId))
                return candidate;
        }
    }
}

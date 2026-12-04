using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Loading;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Types.TriggerRig;

namespace Reeve.PluginHost.Tests.Types;

public sealed class TriggerTypeEndpointsTests
{
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task An_arm_creates_the_trigger_with_its_configuration_and_starts_it()
    {
        using var probe = new ProbeFile();
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var subject = Guid.NewGuid();
        var binding = await rig.OpenTriggerScopeAsync(subjectId: subject);
        var request = Arm(Firing, ("probe", probe.Path), ("fire", "start"), ("key", "configured-key"));

        await rig.ArmAsync(binding, request);

        probe.Lines().Should().Contain("start").And.Contain($"owner:{request.OwnerUserId:N}").And.Contain("config:fire,key,probe");
        var fire = fires.Requests.Should().ContainSingle().Which;
        fire.FireKey.Should().Be("configured-key");
        fire.SubjectId.Should().Be(subject);
    }

    [Fact]
    public async Task An_unknown_trigger_type_answers_trigger_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();

        var failure = await rig.ArmFailureAsync(binding, Arm("pool-fixture.nothing-like-it"));

        failure.Code.Should().Be(PluginCallCodes.TriggerUnknown);
        failure.Message.Should().Contain("pool-fixture.nothing-like-it");
    }

    [Fact]
    public async Task A_second_arm_of_one_binding_is_refused()
    {
        using var first = new ProbeFile();
        using var second = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", first.Path)));

        var failure = await rig.ArmFailureAsync(binding, Arm(Firing, ("probe", second.Path)));

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        second.Lines().Should().BeEmpty("the refused arm creates nothing");
        first.Lines().Count(line => line == "start").Should().Be(1);
    }

    [Fact]
    public async Task A_second_arm_while_the_first_is_starting_is_refused()
    {
        using var probe = new ProbeFile();
        using var second = new ProbeFile();
        var gate = GateIn(probe, "start.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        var first = rig.ArmAsync(binding, Arm(Gated, ("probe", probe.Path), ("gate", gate)));
        try
        {
            await probe.WaitForLineAsync("entered");

            var failure = await rig.ArmFailureAsync(binding, Arm(Firing, ("probe", second.Path)));

            failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        }
        finally
        {
            Release(gate);
        }

        await Guarded.For(first, "the first arm to answer");
        second.Lines().Should().BeEmpty();
    }

    [Fact]
    public async Task A_trigger_whose_create_throws_fails_the_arm_as_a_plugin_failure()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();

        var failure = await rig.ArmFailureAsync(binding, Arm(Firing, ("create", "throw")));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("create throws");
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path)));
        probe.Lines().Should().Contain("start", "a failed arm leaves the binding free to arm again");
    }

    [Fact]
    public async Task A_trigger_whose_start_throws_is_disposed_and_fails_the_arm()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();

        var failure = await rig.ArmFailureAsync(binding, Arm(Firing, ("probe", probe.Path), ("start", "throw")));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("start throws");
        probe.Lines().Should().Contain("dispose").And.NotContain("stop");
    }

    [Fact]
    public async Task A_fire_before_the_arm_call_returned_reaches_the_backend()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("key", "early")));

        fires.Requests.Should().ContainSingle().Which.FireKey.Should().Be("early");
    }

    [Fact]
    public async Task Fires_of_one_arm_reach_the_backend_in_the_order_they_were_made()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("count", "20"), ("key", "k"), ("payload", "indexed")));

        await fires.WaitForAsync(20);
        fires.Requests.Select(request => request.FireKey).Should().Equal(Enumerable.Range(0, 20).Select(index => $"k-{index}"));
        fires.Requests.Select(request => request.Payload!["index"].GetInt32()).Should().Equal(Enumerable.Range(0, 20));
    }

    [Fact]
    public async Task A_fire_carries_its_key_and_its_payload_as_json()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("key", "event:cam|obs:1"), ("payload", "plain")));

        var fire = fires.Requests.Should().ContainSingle().Which;
        fire.FireKey.Should().Be("event:cam|obs:1");
        fire.Payload!["zone"].GetString().Should().Be("driveway");
        fire.Payload["confidence"].GetDouble().Should().Be(0.87);
        fire.Payload["flag"].GetBoolean().Should().BeTrue();
        fire.Payload["nested"].GetProperty("depth").GetInt32().Should().Be(1);
        fire.Payload["nothing"].ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_fire_without_a_key_or_a_payload_carries_neither()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start")));

        var fire = fires.Requests.Should().ContainSingle().Which;
        fire.FireKey.Should().BeNull();
        fire.Payload.Should().BeNull();
    }

    [Fact]
    public async Task A_date_in_a_payload_is_dropped()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("payload", "date")));

        fires.Requests.Should().ContainSingle().Which.Payload!.Keys.Should().Equal("kept");
        var warnings = await WarningsContainingAsync(rig, "offset");
        warnings.Should().Contain(message => message.Contains("when", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_payload_value_that_cannot_be_carried_is_dropped_and_the_rest_arrives()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("payload", "uncarriable")));

        fires.Requests.Should().ContainSingle().Which.Payload!.Keys.Should().Equal("kept");
        var warnings = await WarningsContainingAsync(rig, "bad");
        warnings.Should().Contain(message => message.Contains("System.Func", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_payload_value_whose_serialization_throws_is_dropped_and_the_rest_arrives()
    {
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("fire", "start"), ("payload", "throwing")));

        fires.Requests.Should().ContainSingle().Which.Payload!.Keys.Should().Equal("kept");
        var warnings = await WarningsContainingAsync(rig, "bad");
        warnings.Should().Contain(message => message.Contains("ThrowingValue", StringComparison.Ordinal) && message.Contains("ArgumentException", StringComparison.Ordinal));
        warnings.Should().NotContain(message => message.Contains("secret-in-the-message", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fire_the_backend_refuses_does_not_throw_into_the_plugin()
    {
        using var probe = new ProbeFile();
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        fires.Fault = new PoolCallException("fire_refused", "The binding is not an armed trigger.");
        var binding = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("fire", "start"), ("payload", "plain")));

        probe.Lines().Should().Contain("fired:0").And.NotContain(line => line.StartsWith("fire-threw", StringComparison.Ordinal));
        var warnings = await WarningsContainingAsync(rig, "fire_refused");
        warnings.Should().NotContain(message => message.Contains("driveway", StringComparison.Ordinal), "a dropped fire logs no payload");
    }

    [Fact]
    public async Task A_fire_after_the_scope_closed_does_not_throw_into_the_plugin()
    {
        using var probe = new ProbeFile();
        var gate = GateIn(probe, "fire.gate");
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("fire", $"gate-after-close:{gate}")));
        await rig.CloseScopeAsync(binding);

        Release(gate);

        await probe.WaitForLineAsync("fired:0");
        probe.Lines().Should().NotContain(line => line.StartsWith("fire-threw", StringComparison.Ordinal));
        fires.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_start_token_stays_live_after_the_arm_answered_and_is_cancelled_at_stop()
    {
        using var probe = new ProbeFile();
        var gate = GateIn(probe, "fire.gate");
        TriggerFireAnswers fires = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => fires = started.AnswerTriggerFires());
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("fire", $"gate:{gate}"), ("fire-stop", "true"), ("payload", "token")));

        Release(gate);
        await fires.WaitForAsync(1);
        await rig.StopTriggerAsync(binding);

        fires.Requests.Should().HaveCount(2);
        fires.Requests[0].Payload!["cancelled"].GetBoolean().Should().BeFalse("the arm call that started the trigger is over");
        fires.Requests[1].Payload!["cancelled"].GetBoolean().Should().BeTrue("a stop cancels the lifetime before it calls StopAsync");
    }

    [Fact]
    public async Task A_scope_close_stops_and_disposes_a_trigger_that_was_not_stopped()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path)));

        await rig.CloseScopeAsync(binding);

        EndOf(probe).Should().Equal("stop", "dispose");
    }

    [Fact]
    public async Task A_scope_close_cancels_the_lifetime_a_waiting_trigger_holds()
    {
        using var probe = new ProbeFile();
        var gate = GateIn(probe, "fire.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("fire", $"gate:{gate}")));

        await rig.CloseScopeAsync(binding);

        await probe.WaitForLineAsync("gate-cancelled");
    }

    [Fact]
    public async Task A_trigger_whose_stop_blocks_its_thread_does_not_keep_the_close_handler_from_answering_its_cancellation()
    {
        using var probe = new ProbeFile();
        var gate = GateIn(probe, "stop.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("stop", $"block:{gate}")));
        try
        {
            var closing = rig.CloseScopeAsync(binding, CloseDeadline);
            await probe.WaitForLineAsync("stop");
            rig.Pair.TimeB.Advance(CloseDeadline);

            var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(closing, "the close handler to answer its deadline"));

            failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        }
        finally
        {
            Release(gate);
        }
    }

    [Fact]
    public async Task A_blocked_close_frees_its_inbound_slot()
    {
        using var probe = new ProbeFile();
        var gate = GateIn(probe, "stop.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        var other = Guid.NewGuid();
        await rig.OpenScopeAsync(other);
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path), ("stop", $"block:{gate}")));
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parks = new List<Task>();
        try
        {
            var closing = rig.CloseScopeAsync(binding, CloseDeadline);
            await probe.WaitForLineAsync("stop");
            rig.Pair.TimeB.Advance(CloseDeadline);
            await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(closing, "the close handler to answer its deadline"));

            for (var call = 0; call < new PoolSessionOptions().MaxConcurrentInbound; call++)
            {
                parks.Add(rig.ParkAsync(other));
            }

            for (var call = 0; call < parks.Count; call++)
            {
                await Guarded.For(rig.TypeProbe.ParksEntered.WaitAsync(), "every further call to be admitted");
            }

            parks.Should().OnlyContain(park => !park.IsCompleted, "no further call is answered busy");
        }
        finally
        {
            parking.Release();
            Release(gate);
        }

        await Guarded.For(Task.WhenAll(parks), "the further calls to end");
    }

    [Fact]
    public async Task A_stopped_trigger_is_disposed_and_not_stopped_again_at_close()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path)));

        await rig.StopTriggerAsync(binding);
        await rig.StopTriggerAsync(binding);
        await rig.CloseScopeAsync(binding);

        EndOf(probe).Should().Equal("stop", "dispose");
    }

    [Fact]
    public async Task Stop_of_a_binding_without_an_arm_answers_success()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();

        var answer = await rig.StopTriggerAsync(binding);

        answer.Should().NotBeNull();
    }

    [Fact]
    public async Task An_arm_whose_call_was_cancelled_is_stopped_and_disposed_when_its_start_returns()
    {
        using var probe = new ProbeFile();
        using var cancelled = new ProbeFile();
        var gate = GateIn(probe, "start.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();
        using var cancel = new CancellationTokenSource();
        var arming = rig.ArmAsync(binding, Arm(Gated, ("probe", probe.Path), ("gate", gate), ("cancelled", cancelled.Path)), cancel.Token);
        try
        {
            await probe.WaitForLineAsync("entered");
            await cancel.CancelAsync();
            await cancelled.WaitForLineAsync("cancelled");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => arming);
        }
        finally
        {
            Release(gate);
        }

        await probe.WaitForLineAsync("dispose");
        await rig.StopTriggerAsync(binding);
        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().Equal("entered", "started", "stop", "dispose");
    }

    [Fact]
    public async Task Trigger_factories_are_read_once_per_context()
    {
        using var first = new ProbeFile();
        using var second = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var one = await rig.OpenTriggerScopeAsync();
        var two = await rig.OpenTriggerScopeAsync();

        await rig.ArmAsync(one, Arm(Firing, ("probe", first.Path)));
        await rig.ArmAsync(two, Arm(Firing, ("probe", second.Path)));

        var firstFactory = first.Lines().Single(line => line.StartsWith("factory:", StringComparison.Ordinal));
        second.Lines().Should().Contain(firstFactory);
    }

    [Fact]
    public async Task A_retired_context_is_collected_though_a_trigger_was_armed_and_closed()
    {
        using var probe = new ProbeFile();
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var old = await rig.OpenTriggerScopeAsync("sha-old");
        await rig.ArmAsync(old, Arm(Firing, ("probe", probe.Path), ("fire", "start"), ("payload", "plain")));
        await rig.OpenTriggerScopeAsync("sha-new");

        await rig.CloseScopeAsync(old);

        rig.Types.ContextCount.Should().Be(1);
        CollectionOf(created[0]).Should().BeTrue("nothing the pool keeps for a trigger holds the retired context");
    }

    private static string[] EndOf(ProbeFile probe) => [.. probe.Lines().Where(line => line is "stop" or "dispose")];

    private static async Task<IReadOnlyList<string>> WarningsContainingAsync(PoolRig rig, string text)
    {
        await rig.WaitUntilAsync(() => Warnings(rig).Any(message => message.Contains(text, StringComparison.Ordinal)));
        return Warnings(rig);
    }

    private static IReadOnlyList<string> Warnings(PoolRig rig) =>
        rig.Recorded<LogBatch>().SelectMany(batch => batch.Entries).Where(entry => entry.Level == (int)LogLevel.Warning).Select(entry => entry.Message).ToList();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool CollectionOf(WeakReference context)
    {
        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }
}

[Collection(PoolBlockMarksCollection.Name)]
public sealed class TriggerTypeEndpointsMarkTests
{
    [Fact]
    public async Task A_registration_that_throws_while_its_triggers_are_listed_is_factory_failed_and_read_again_next_time()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenTriggerScopeAsync();

        using (new EnvironmentMark("POOL_TRIGGER_LISTING_MARK"))
        {
            var failure = await rig.ArmFailureAsync(binding, Arm(Firing, ("probe", probe.Path)));

            failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
            failure.Message.Should().Contain("PoolTriggerRegistration");
        }

        await rig.ArmAsync(binding, Arm(Firing, ("probe", probe.Path)));

        probe.Lines().Should().Contain("start");
    }
}

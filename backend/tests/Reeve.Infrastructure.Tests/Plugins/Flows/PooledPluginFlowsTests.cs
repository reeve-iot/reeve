using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class PooledPluginFlowsTests
{
    private const string TypeId = ScopeRig.TypeId;
    private const string SecondPool = "second";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly IReadOnlyDictionary<string, object?> Answers = new Dictionary<string, object?> { ["host"] = "h" };

    private static readonly FlowStep WireStep = new("first", "First", null, FlowStepMode.InfoMessage, null, null, null, false, null, null, null);

    private static readonly FlowResultWire Polled = new(FlowResultKind.Poll, null, null, null, "wait", 500);

    public static TheoryData<string, FlowLookup> CapabilityAndFlowLookups => new()
    {
        { PluginCallCodes.CapabilityMissing, FlowLookup.NoFlows },
        { PluginCallCodes.FlowUnknown, FlowLookup.UnknownFlow },
    };

    public static TheoryData<string, FlowLookup> InstanceLookups => new()
    {
        { PluginCallCodes.CapabilityMissing, FlowLookup.NoFlows },
        { PluginCallCodes.FlowUnknown, FlowLookup.UnknownFlow },
        { PluginCallCodes.InstanceUnknown, FlowLookup.NotRunning },
    };

    [Fact]
    public async Task A_scope_is_opened_per_call_with_the_caller_s_host_services_and_closed_after_it()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => Polled);
        var fakes = PoolHostFakes.Create();
        var subject = Guid.NewGuid();

        var answer = await rig.ConfigSubmitAsync(ConfigContext(fakes.Host), subject);
        await rig.ConfigSubmitAsync(ConfigContext(fakes.Host), subject);

        answer.Lookup.Should().Be(FlowLookup.Found);
        rig.Scope.Opened.Should().HaveCount(2);
        var opened = rig.Scope.Opened.First();
        opened.SubjectId.Should().Be(subject);
        opened.Grant.PluginTypeId.Should().Be(TypeId);
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scope.FileLists.Asked.Should().Equal(rig.Path, rig.Path);
        opened.Grant.ReplicaId.Should().Be("backend-replica");
        opened.Grant.GrantedPermissions.Should().Equal("devices.read");
        rig.Scope.Closed.Should().HaveCount(2);
        rig.Scope.Closed.Select(closed => closed.BindingId).Should().BeEquivalentTo(rig.Scope.Opened.Select(request => request.BindingId));
        rig.Scope.Bindings.Find(opened.BindingId, rig.Scope.Replica.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task A_scope_is_closed_when_the_call_fails()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => throw new PoolCallException(PluginCallCodes.PluginFailed, "refused"));

        var submit = () => rig.ConfigSubmitAsync(ConfigContext());

        (await submit.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        await rig.Scope.WaitForClosedAsync(1);
        rig.Scope.Closed.Single().BindingId.Should().Be(rig.Scope.Opened.Single().BindingId);
    }

    [Fact]
    public async Task A_start_scope_holds_no_facade()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, _ => new FlowStepAnswer(WireStep));

        var answer = await rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);

        answer.Value!.Id.Should().Be("first");
        var grant = rig.Scope.Opened.Single().Grant;
        grant.Facades.Should().BeEmpty();
        grant.Egress.Should().BeNull();
        grant.GrantedPermissions.Should().BeEmpty();
        grant.ReplicaId.Should().Be("deny-all");
    }

    [Fact]
    public async Task A_submit_carries_its_answers_and_context_to_the_pool()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => Polled);
        var context = ConfigContext();

        await rig.ConfigSubmitAsync(context);

        var request = rig.Script.Requests<ConfigSubmitRequest>(FlowTargets.ConfigSubmit).Single();
        request.StepId.Should().Be("step");
        request.Answers["host"].GetString().Should().Be("h");
        request.Context.FlowId.Should().Be(context.FlowId);
        request.Context.UserId.Should().Be(context.UserId);
    }

    [Fact]
    public async Task A_submit_carries_the_caller_s_bound_plus_the_slack()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var bound = TimeSpan.FromSeconds(40);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Polled;
        });

        var submit = rig.Pooled.ConfigSubmitAsync(rig.Type, "step", Answers, ConfigContext(), Guid.NewGuid(), bound, CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.Time.WaitForTimerAsync(bound + TimeSpan.FromSeconds(10), 2);
        rig.Scope.Time.Advance(bound + TimeSpan.FromSeconds(9));

        submit.IsCompleted.Should().BeFalse();

        rig.Scope.Time.Advance(TimeSpan.FromSeconds(1));
        await FailsAtItsDeadline(submit);
    }

    [Fact]
    public async Task A_start_carries_the_call_deadline()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new FlowStepAnswer(null);
        });

        var timers = rig.Scope.Time.CreatedCount(PoolDeadlines.Call);

        var start = rig.Pooled.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.Time.WaitForTimerAsync(PoolDeadlines.Call, timers + 3);
        rig.Scope.Time.Advance(PoolDeadlines.Call - TimeSpan.FromSeconds(1));

        start.IsCompleted.Should().BeFalse();

        rig.Scope.Time.Advance(TimeSpan.FromSeconds(1));
        await FailsAtItsDeadline(start);
    }

    [Fact]
    public async Task An_ended_call_carries_the_call_deadline()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<FlowEndedRequest, PoolEmpty>(FlowTargets.ConfigEnded, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new PoolEmpty();
        });
        var timers = rig.Scope.Time.CreatedCount(PoolDeadlines.Call);

        var ended = rig.Pooled.ConfigEndedAsync(rig.Type, "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.Time.WaitForTimerAsync(PoolDeadlines.Call, timers + 3);
        rig.Scope.Time.Advance(PoolDeadlines.Call);

        await FailsAtItsDeadline(ended);
    }

    [Fact]
    public async Task A_cancelled_submit_cancels_the_pool_call_and_closes_the_scope()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scope.OnClose = async (_, token) =>
        {
            closeParked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return Polled;
        });
        using var cancel = new CancellationTokenSource();

        var submit = rig.ConfigSubmitAsync(ConfigContext(), cancellationToken: cancel.Token);
        await entered.Task.WaitAsync(HangGuard);
        await cancel.CancelAsync();

        await submit.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await cancelled.Task.WaitAsync(HangGuard);
        await closeParked.Task.WaitAsync(HangGuard);
        rig.Scope.Closed.Single().BindingId.Should().Be(rig.Scope.Opened.Single().BindingId);
    }

    [Fact]
    public async Task A_submit_that_failed_does_not_wait_for_the_close()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var closeParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scope.OnClose = async (_, token) =>
        {
            closeParked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => throw new PoolCallException(PluginCallCodes.PluginFailed, "refused"));

        var submit = () => rig.ConfigSubmitAsync(ConfigContext()).WaitAsync(HangGuard);

        await submit.Should().ThrowAsync<PooledPluginCallException>();
        await closeParked.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_flow_call_carries_the_flow_owner_of_its_type()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => Polled);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, _ => new FlowStepAnswer(WireStep));
        rig.Script.On<FlowEndedRequest, PoolEmpty>(FlowTargets.ConfigEnded, _ => new PoolEmpty());

        await rig.ConfigSubmitAsync(ConfigContext());
        await rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);
        await rig.Flows.ConfigEndedAsync(rig.Type, "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        var owner = PoolOwners.TypeWork(TypeId, PoolWork.Flow);
        rig.Scope.Calls.OwnersOf(FlowTargets.ConfigSubmit).Should().ContainSingle().Which.Should().Be(owner);
        rig.Scope.Calls.OwnersOf(FlowTargets.ConfigStart).Should().ContainSingle().Which.Should().Be(owner);
        rig.Scope.Calls.OwnersOf(FlowTargets.ConfigEnded).Should().ContainSingle().Which.Should().Be(owner);
        rig.Scope.Calls.OptionsOf(FlowTargets.ConfigSubmit).Should().ContainSingle().Which.Work.Should().Be(PoolWork.Flow);
    }

    [Fact]
    public async Task A_replica_lost_between_the_open_and_the_answer_answers_retry()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Polled;
        });

        var submit = rig.ConfigSubmitAsync(ConfigContext());
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.LosePoolAsync();

        var answer = await submit.WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Submit this step again");
    }

    [Fact]
    public async Task A_replica_lost_during_the_open_of_a_submit_answers_retry()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scope.OnOpen = async (_, token) =>
        {
            opening.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        var submit = rig.ConfigSubmitAsync(ConfigContext());
        await opening.Task.WaitAsync(HangGuard);
        await rig.Scope.LosePoolAsync();

        var answer = await submit.WaitAsync(HangGuard);

        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>();
        rig.Scope.Calls.CountOf(FlowTargets.ConfigSubmit).Should().Be(0);
    }

    [Fact]
    public async Task An_open_during_a_relaunch_waits_and_the_step_runs_on_the_new_replica()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Launched);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => Polled);
        await rig.Scope.LoseReplicaAsync();
        var deadline = PooledDeadlines.Over(TimeSpan.FromSeconds(30));
        var pending = rig.Scope.Time.CreatedCount(deadline);

        var submit = rig.ConfigSubmitAsync(ConfigContext(), bound: TimeSpan.FromSeconds(30));
        await rig.Scope.Time.WaitForTimerAsync(deadline, pending + 1);
        await rig.Scope.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Scope.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Scope.PublishAsync(2);

        var answer = await submit.WaitAsync(HangGuard);

        answer.Value.Should().BeOfType<ConfigFlowResult.Poll>();
        rig.Scope.Calls.CountOf(FlowTargets.ConfigSubmit).Should().Be(1);
    }

    [Fact]
    public async Task Pool_loss_during_a_start_is_thrown()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new FlowStepAnswer(null);
        });

        var start = rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.LosePoolAsync();

        var failure = await start.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task Pool_loss_during_an_ended_call_is_thrown()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Script.On<FlowEndedRequest, PoolEmpty>(FlowTargets.ConfigEnded, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new PoolEmpty();
        });

        var ended = rig.Flows.ConfigEndedAsync(rig.Type, "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Scope.LosePoolAsync();

        var failure = await ended.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_start_while_no_replica_runs_fails_pool_not_running_at_the_call_deadline()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Launched);
        await rig.Scope.LoseReplicaAsync();
        var before = rig.Scope.Time.CreatedCount(PoolDeadlines.Call);

        var start = rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);
        await rig.Scope.Time.WaitForTimerAsync(PoolDeadlines.Call, before + 1);
        start.IsCompleted.Should().BeFalse();
        rig.Scope.Time.Advance(PoolDeadlines.Call);

        var failure = await start.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_submit_while_no_replica_runs_answers_retry_at_its_deadline()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Launched);
        await rig.Scope.LoseReplicaAsync();
        var bound = TimeSpan.FromSeconds(40);
        var deadline = PooledDeadlines.Over(bound);
        var before = rig.Scope.Time.CreatedCount(deadline);

        var submit = rig.ConfigSubmitAsync(ConfigContext(), bound: bound);
        await rig.Scope.Time.WaitForTimerAsync(deadline, before + 1);
        submit.IsCompleted.Should().BeFalse();
        rig.Scope.Time.Advance(deadline);

        var answer = await submit.WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task A_flow_of_a_type_in_a_pool_that_is_not_connected_answers_its_loss_answer_at_once()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        var timersBefore = rig.Scope.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var answer = await rig.ConfigSubmitAsync(ConfigContext(), bound: TimeSpan.FromSeconds(60)).WaitAsync(HangGuard);

        rig.Scope.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(timersBefore);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>();
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_without_a_loss_answer_fails_at_once_naming_the_pool()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        var timersBefore = rig.Scope.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var start = rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);

        var failure = await start.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded, "the flow answers a loss as it answers its deadline");
        failure.Which.Message.Should().Contain($"'{SecondPool}'").And.Contain("not connected");
        rig.Scope.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(timersBefore);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_that_meets_the_missing_proxy_section_answers_its_text_and_is_not_a_crash()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        await rig.Scope.AddPool(SecondPool).PublishAsync();
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        var subject = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(subject));

        var answer = await rig.ConfigSubmitAsync(ConfigContext(fakes.Host), subject);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message
            .Should().Be(PooledCallFailures.ProxyAddressMissing(TypeId, SecondPool).Message);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_submit_that_meets_the_missing_proxy_section_answers_its_text_and_is_not_a_crash()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        await rig.Scope.AddPool(SecondPool).PublishAsync();
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        var instanceId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(instanceId));

        var answer = await rig.Flows.RepairSubmitAsync(
            rig.Type, "step", Answers, RepairContext(instanceId, fakes.Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message
            .Should().Be(PooledCallFailures.ProxyAddressMissing(TypeId, SecondPool).Message);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task An_action_submit_that_meets_the_missing_proxy_section_answers_its_text_and_is_not_a_crash()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        await rig.Scope.AddPool(SecondPool).PublishAsync();
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId);
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(instanceId));

        var answer = await rig.Flows.ActionSubmitAsync(
            TypeId, "step", Answers, ActionContext(instanceId, fakes.Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message
            .Should().Be(PooledCallFailures.ProxyAddressMissing(TypeId, SecondPool).Message);
        rig.Scope.Opened.Should().BeEmpty();
    }

    private const string NonHostText = "The plugin type 'scope.fixture' runs in the pool 'second', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).";

    [Fact]
    public async Task A_config_submit_on_a_replica_that_does_not_host_the_pool_answers_the_named_refusal()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPool(SecondPool, NonHostText);

        var answer = await rig.ConfigSubmitAsync(ConfigContext()).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Be(NonHostText);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_submit_on_a_replica_that_does_not_host_the_pool_answers_the_named_refusal()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPool(SecondPool, NonHostText);

        var answer = await rig.Flows.RepairSubmitAsync(
            rig.Type, "step", Answers, RepairContext(Guid.NewGuid(), PoolHostFakes.Create().Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Be(NonHostText);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task An_action_submit_on_a_replica_that_does_not_host_the_pool_answers_the_named_refusal()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPool(SecondPool, NonHostText);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId);

        var answer = await rig.Flows.ActionSubmitAsync(
            TypeId, "step", Answers, ActionContext(instanceId, PoolHostFakes.Create().Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Be(NonHostText);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_config_submit_at_a_replica_whose_pool_another_host_now_has_ends_the_flow_with_an_error_that_says_to_start_it_again()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPoolHostedBy(SecondPool, NonHostText);

        var answer = await rig.ConfigSubmitAsync(ConfigContext()).WaitAsync(HangGuard);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Be(PooledPluginFlows.HostChangedMessage);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_submit_at_a_replica_whose_pool_another_host_now_has_ends_the_flow_with_an_error_that_says_to_start_it_again()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPoolHostedBy(SecondPool, NonHostText);

        var answer = await rig.Flows.RepairSubmitAsync(
            rig.Type, "step", Answers, RepairContext(Guid.NewGuid(), PoolHostFakes.Create().Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Value.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Be(PooledPluginFlows.HostChangedMessage);
    }

    [Fact]
    public async Task An_action_submit_at_a_replica_whose_pool_another_host_now_has_ends_the_flow_with_an_error_that_says_to_start_it_again()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPoolHostedBy(SecondPool, NonHostText);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId);

        var answer = await rig.Flows.ActionSubmitAsync(
            TypeId, "step", Answers, ActionContext(instanceId, PoolHostFakes.Create().Host), TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        answer.Value.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Be(PooledPluginFlows.HostChangedMessage);
    }

    [Fact]
    public async Task A_flow_start_on_a_replica_that_does_not_host_the_pool_fails_with_the_named_refusal()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.AddPool(SecondPool);
        rig.Scope.Assignments.Assign(TypeId, SecondPool);
        rig.Scope.Refusals.RefusingPool(SecondPool, NonHostText);

        var start = rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);

        var failure = await start.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be("not_pool_host");
        failure.Which.Message.Should().Be(NonHostText);
    }

    [Fact]
    public async Task A_submit_whose_verification_met_no_pool_fails_with_the_verification_failure_for_the_default_pool()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Scope.Verification.FailWith(rig.Scope.Failures.PoolNotRunningForVerification(TypeId, PoolIds.Default, rig.Scope.Failures.PoolEndedReason(PoolIds.Default)));

        var submit = rig.ConfigSubmitAsync(ConfigContext());

        var failure = await submit.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Which.VerificationProblem.Should().NotBeNull();
    }

    [Fact]
    public async Task A_start_with_no_step_answers_no_start_step()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, _ => new FlowStepAnswer(null));

        var answer = await rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoStartStep);
    }

    [Fact]
    public async Task A_config_start_without_a_flow_factory_answers_no_flows()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<PoolEmpty, FlowStepAnswer>(FlowTargets.ConfigStart, _ => throw new PoolCallException(PluginCallCodes.CapabilityMissing, "none"));

        var answer = await rig.Flows.ConfigStartAsync(rig.Type, Guid.NewGuid(), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
        await rig.Scope.WaitForClosedAsync(1);
    }

    [Theory]
    [MemberData(nameof(CapabilityAndFlowLookups))]
    public async Task A_config_submit_lookup_answer_maps_to_the_seam_lookup(string code, FlowLookup expected)
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => throw new PoolCallException(code, "answer"));

        var answer = await rig.ConfigSubmitAsync(ConfigContext());

        answer.Lookup.Should().Be(expected);
        answer.Value.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(CapabilityAndFlowLookups))]
    public async Task A_repair_start_lookup_answer_maps_to_the_seam_lookup(string code, FlowLookup expected)
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<RepairStartRequest, FlowStepAnswer>(FlowTargets.RepairStart, _ => throw new PoolCallException(code, "answer"));

        var answer = await rig.Flows.RepairStartAsync(Guid.NewGuid(), rig.Type, "repair", CancellationToken.None);

        answer.Lookup.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(CapabilityAndFlowLookups))]
    public async Task A_repair_submit_lookup_answer_maps_to_the_seam_lookup(string code, FlowLookup expected)
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<RepairSubmitRequest, FlowResultWire>(FlowTargets.RepairSubmit, _ => throw new PoolCallException(code, "answer"));

        var answer = await rig.Flows.RepairSubmitAsync(rig.Type, "step", Answers, RepairContext(Guid.NewGuid()), TimeSpan.FromSeconds(30), CancellationToken.None);

        answer.Lookup.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(InstanceLookups))]
    public async Task An_action_submit_lookup_answer_maps_to_the_seam_lookup(string code, FlowLookup expected)
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId);
        rig.Script.On<ActionSubmitRequest, FlowResultWire>(FlowTargets.ActionSubmit, _ => throw new PoolCallException(code, "answer"));

        var answer = await rig.Flows.ActionSubmitAsync(TypeId, "step", Answers, ActionContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);

        answer.Lookup.Should().Be(expected);
    }

    [Fact]
    public async Task An_ended_call_for_a_type_without_a_flow_does_nothing()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<FlowEndedRequest, PoolEmpty>(FlowTargets.ConfigEnded, _ => throw new PoolCallException(PluginCallCodes.CapabilityMissing, "none"));

        await rig.Flows.ConfigEndedAsync(rig.Type, "flow", ConfigFlowEndReason.Failed, CancellationToken.None);

        var ended = rig.Script.Requests<FlowEndedRequest>(FlowTargets.ConfigEnded).Single();
        ended.FlowId.Should().Be("flow");
        ended.Reason.Should().Be(FlowEndReason.Failed);
        await rig.Scope.WaitForClosedAsync(1);
    }

    [Fact]
    public async Task A_repair_start_carries_the_flow_id_and_the_instance_as_the_subject()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<RepairStartRequest, FlowStepAnswer>(FlowTargets.RepairStart, _ => new FlowStepAnswer(WireStep));
        var instanceId = Guid.NewGuid();

        var answer = await rig.Flows.RepairStartAsync(instanceId, rig.Type, "repair", CancellationToken.None);

        answer.Value!.Id.Should().Be("first");
        rig.Script.Requests<RepairStartRequest>(FlowTargets.RepairStart).Single().RepairFlowId.Should().Be("repair");
        var opened = rig.Scope.Opened.Single();
        opened.SubjectId.Should().Be(instanceId);
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scope.FileLists.Asked.Should().ContainSingle().Which.Should().Be(rig.Path);
        opened.Grant.Facades.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_submit_uses_the_context_s_host_services_and_instance()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<RepairSubmitRequest, FlowResultWire>(FlowTargets.RepairSubmit, _ => Polled);
        var instanceId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();

        await rig.Flows.RepairSubmitAsync(rig.Type, "step", Answers, RepairContext(instanceId, fakes.Host), TimeSpan.FromSeconds(30), CancellationToken.None);

        var opened = rig.Scope.Opened.Single();
        opened.SubjectId.Should().Be(instanceId);
        opened.Grant.ReplicaId.Should().Be("backend-replica");
        var request = rig.Script.Requests<RepairSubmitRequest>(FlowTargets.RepairSubmit).Single();
        request.RepairFlowId.Should().Be("repair");
        request.Context.PluginInstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task A_repair_scope_uses_the_installed_path_whether_or_not_the_instance_runs()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<RepairStartRequest, FlowStepAnswer>(FlowTargets.RepairStart, _ => new FlowStepAnswer(WireStep));
        var running = Guid.NewGuid();
        var stopped = Guid.NewGuid();
        rig.Serve(running, "/plugins/older-version.dll");
        var router = new PluginFlows(rig.InProcess, rig.Pooled, rig.Registry, rig.Instances);

        await router.RepairStartAsync(running, TypeId, "repair", CancellationToken.None).WaitAsync(HangGuard);
        await router.RepairStartAsync(stopped, TypeId, "repair", CancellationToken.None).WaitAsync(HangGuard);

        rig.Scope.Opened.Select(request => request.Grant.AssemblyPath).Should().Equal(FakeFileLists.EntryInBuild, FakeFileLists.EntryInBuild);
        rig.Scope.FileLists.Asked.Should().Equal(rig.Path, rig.Path);
        rig.Scope.Opened.Select(request => request.SubjectId).Should().BeEquivalentTo([running, stopped]);
    }

    [Fact]
    public async Task An_action_submit_scope_uses_the_installed_path_and_its_subject_is_the_instance()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ActionSubmitRequest, FlowResultWire>(FlowTargets.ActionSubmit, _ => Polled);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId, "/plugins/older-version.dll");
        var fakes = PoolHostFakes.Create();

        var answer = await rig.Flows.ActionSubmitAsync(TypeId, "step", Answers, ActionContext(instanceId, fakes.Host), TimeSpan.FromSeconds(30), CancellationToken.None);

        answer.Value.Should().BeOfType<ConfigFlowResult.Poll>();
        var opened = rig.Scope.Opened.Single();
        opened.SubjectId.Should().Be(instanceId);
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scope.FileLists.Asked.Should().ContainSingle().Which.Should().Be(rig.Path);
        opened.Grant.ReplicaId.Should().Be("backend-replica");
        var request = rig.Script.Requests<ActionSubmitRequest>(FlowTargets.ActionSubmit).Single();
        request.InstanceId.Should().Be(instanceId);
        request.ActionId.Should().Be("action");
        rig.Scope.Calls.OwnersOf(FlowTargets.ActionSubmit).Should().ContainSingle().Which.Should().Be(PoolOwners.TypeWork(TypeId, PoolWork.Flow));
    }

    [Fact]
    public async Task An_action_submit_of_a_type_whose_assembly_does_not_resolve_is_refused_naming_the_type()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var instanceId = Guid.NewGuid();
        rig.Serve(instanceId);
        rig.Registry.Unregister(TypeId);

        var submit = () => rig.Flows.ActionSubmitAsync(TypeId, "step", Answers, ActionContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);

        (await submit.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(TypeId);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task An_action_submit_for_an_instance_that_is_not_running_answers_not_running_without_a_scope()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);

        var answer = await rig.Flows.ActionSubmitAsync(TypeId, "step", Answers, ActionContext(Guid.NewGuid()), TimeSpan.FromSeconds(30), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NotRunning);
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_submit_answer_with_a_final_configuration_comes_back_as_clr_values()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var finish = new FlowResultWire(
            FlowResultKind.Finish,
            null,
            new Dictionary<string, JsonElement> { ["host"] = JsonSerializer.SerializeToElement("h"), ["port"] = JsonSerializer.SerializeToElement(8080) },
            null,
            null,
            null);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => finish);

        var answer = await rig.ConfigSubmitAsync(ConfigContext());

        answer.Value.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig.Should().Equal(
            new Dictionary<string, object?> { ["host"] = "h", ["port"] = 8080L });
    }

    [Fact]
    public async Task A_result_the_backend_does_not_accept_is_thrown_as_malformed()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        rig.Script.On<ConfigSubmitRequest, FlowResultWire>(FlowTargets.ConfigSubmit, _ => new FlowResultWire(FlowResultKind.Next, null, null, null, null, null));

        var submit = () => rig.ConfigSubmitAsync(ConfigContext());

        (await submit.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
        await rig.Scope.WaitForClosedAsync(1);
    }

    [Fact]
    public async Task An_answer_of_another_clr_type_is_refused_before_a_scope_is_opened()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Connecting);
        var answers = new Dictionary<string, object?> { ["port"] = 8080 };

        var submit = () => rig.Flows.ConfigSubmitAsync(rig.Type, "step", answers, ConfigContext(), Guid.NewGuid(), TimeSpan.FromSeconds(30), CancellationToken.None);

        (await submit.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("'port'");
        rig.Scope.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task Actions_come_from_the_instance_menu()
    {
        await using var instance = await InstanceRig.StartAsync(
            [InstanceContracts.Actions],
            new InstanceMenu(null, null, [new ActionFlowEntry("restart", "Restart", "capability"), new ActionFlowEntry("reset", "Reset", null)], []));
        await using var bare = await InstanceRig.StartAsync([InstanceContracts.Input], new InstanceMenu(null, null, null, []));
        var flows = NewFlows(instance.Plugin, bare.Plugin);

        var listed = flows.Actions(instance.Plugin.InstanceId);

        listed.Should().Equal(new ActionEntry("restart", "Restart", "capability"), new ActionEntry("reset", "Reset", null));
        flows.Actions(bare.Plugin.InstanceId).Should().BeEmpty();
        flows.Actions(Guid.NewGuid()).Should().BeEmpty();
    }

    [Fact]
    public async Task Action_texts_over_the_text_limit_are_cut()
    {
        var huge = new string('x', PoolCallLimits.MaxErrorMessageLength + 10);
        await using var instance = await InstanceRig.StartAsync(
            [InstanceContracts.Actions],
            new InstanceMenu(null, null, [new ActionFlowEntry(huge, huge, huge)], []));
        var flows = NewFlows(instance.Plugin);

        var listed = flows.Actions(instance.Plugin.InstanceId).Single();

        listed.ActionId.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        listed.Label.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        listed.RequiredClientCapability.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task Action_start_and_ended_are_calls_on_the_instance()
    {
        await using var instance = await InstanceRig.StartAsync([InstanceContracts.Actions], new InstanceMenu(null, null, [], []));
        instance.Caller.On<ActionStartRequest, FlowStepAnswer>(FlowTargets.ActionStart, _ => new FlowStepAnswer(WireStep));
        instance.Caller.On<ActionEndedRequest, PoolEmpty>(FlowTargets.ActionEnded, _ => new PoolEmpty());
        var flows = NewFlows(instance.Plugin);
        var id = instance.Plugin.InstanceId;

        var started = await flows.ActionStartAsync(id, "restart", CancellationToken.None);
        await flows.ActionEndedAsync(id, "restart", "flow", ConfigFlowEndReason.Expired, CancellationToken.None);

        started.Value!.Id.Should().Be("first");
        instance.Caller.Requests<ActionStartRequest>(FlowTargets.ActionStart).Should().Equal(new ActionStartRequest(id, "restart"));
        instance.Caller.Requests<ActionEndedRequest>(FlowTargets.ActionEnded).Should().Equal(new ActionEndedRequest(id, "restart", "flow", FlowEndReason.Expired));
        instance.Caller.OwnerOf(FlowTargets.ActionStart).Should().Be(PoolOwners.Instance(id));
        instance.Caller.OwnerOf(FlowTargets.ActionEnded).Should().Be(PoolOwners.Instance(id));
    }

    [Theory]
    [MemberData(nameof(InstanceLookups))]
    public async Task An_action_start_lookup_answer_maps_to_the_seam_lookup(string code, FlowLookup expected)
    {
        await using var instance = await InstanceRig.StartAsync([InstanceContracts.Actions], new InstanceMenu(null, null, [], []));
        instance.Caller.On<ActionStartRequest, FlowStepAnswer>(FlowTargets.ActionStart, _ => throw new PoolCallException(code, "answer"));
        var flows = NewFlows(instance.Plugin);

        var answer = await flows.ActionStartAsync(instance.Plugin.InstanceId, "restart", CancellationToken.None);

        answer.Lookup.Should().Be(expected);
    }

    [Theory]
    [InlineData(PluginCallCodes.CapabilityMissing)]
    [InlineData(PluginCallCodes.FlowUnknown)]
    [InlineData(PluginCallCodes.InstanceUnknown)]
    public async Task An_action_ended_lookup_answer_is_swallowed(string code)
    {
        await using var instance = await InstanceRig.StartAsync([InstanceContracts.Actions], new InstanceMenu(null, null, [], []));
        instance.Caller.On<ActionEndedRequest, PoolEmpty>(FlowTargets.ActionEnded, _ => throw new PoolCallException(code, "answer"));
        var flows = NewFlows(instance.Plugin);

        await flows.ActionEndedAsync(instance.Plugin.InstanceId, "restart", "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        instance.Caller.CountOf(FlowTargets.ActionEnded).Should().Be(1);
    }

    [Fact]
    public async Task An_instance_without_the_actions_contract_answers_no_flows_without_a_call()
    {
        await using var instance = await InstanceRig.StartAsync([InstanceContracts.Input], new InstanceMenu(null, null, null, []));
        var flows = NewFlows(instance.Plugin);

        var started = await flows.ActionStartAsync(instance.Plugin.InstanceId, "restart", CancellationToken.None);
        await flows.ActionEndedAsync(instance.Plugin.InstanceId, "restart", "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        started.Lookup.Should().Be(FlowLookup.NoFlows);
        instance.Caller.CountOf(FlowTargets.ActionStart).Should().Be(0);
        instance.Caller.CountOf(FlowTargets.ActionEnded).Should().Be(0);
    }

    [Fact]
    public async Task An_action_start_for_an_instance_that_is_not_running_answers_not_running()
    {
        var flows = NewFlows();

        var started = await flows.ActionStartAsync(Guid.NewGuid(), "restart", CancellationToken.None);
        await flows.ActionEndedAsync(Guid.NewGuid(), "restart", "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        started.Lookup.Should().Be(FlowLookup.NotRunning);
    }

    [Fact]
    public async Task An_action_start_while_the_pool_is_down_is_thrown()
    {
        await using var instance = await InstanceRig.StartAsync([InstanceContracts.Actions], new InstanceMenu(null, null, [], []));
        instance.Caller.On<ActionStartRequest, FlowStepAnswer>(FlowTargets.ActionStart, _ => throw new PoolCallException(PoolCallCodes.SessionEnded, "gone"));
        var flows = NewFlows(instance.Plugin);

        var start = () => flows.ActionStartAsync(instance.Plugin.InstanceId, "restart", CancellationToken.None);

        (await start.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    private static GuardedFlows NewFlows(params PooledPlugin[] plugins)
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        foreach (var plugin in plugins)
        {
            instances.GetPlugin(plugin.InstanceId).Returns(plugin);
            instances.GetLoadedOrRemotePlugin(plugin.InstanceId).Returns(plugin);
        }

        return new GuardedFlows(new PooledPluginFlows(Substitute.For<IPooledScopes>(), instances, PooledFactories.EmptyRegistry(TimeProvider.System), TimeProvider.System, NullLogger<PooledPluginFlows>.Instance));
    }

    private sealed class GuardedFlows(PooledPluginFlows inner)
    {
        public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(PooledPluginFactory type, Guid subjectId, CancellationToken cancellationToken) =>
            inner.ConfigStartAsync(type, subjectId, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
            PooledPluginFactory type, string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, Guid subjectId, TimeSpan bound, CancellationToken cancellationToken) =>
            inner.ConfigSubmitAsync(type, stepId, answers, context, subjectId, bound, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task ConfigEndedAsync(PooledPluginFactory type, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
            inner.ConfigEndedAsync(type, flowId, reason, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(Guid instanceId, PooledPluginFactory type, string repairFlowId, CancellationToken cancellationToken) =>
            inner.RepairStartAsync(instanceId, type, repairFlowId, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
            PooledPluginFactory type, string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, TimeSpan bound, CancellationToken cancellationToken) =>
            inner.RepairSubmitAsync(type, stepId, answers, context, bound, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public IReadOnlyList<ActionEntry> Actions(Guid instanceId) => inner.Actions(instanceId);

        public Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken) =>
            inner.ActionStartAsync(instanceId, actionId, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
            string pluginTypeId, string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, TimeSpan bound, CancellationToken cancellationToken) =>
            inner.ActionSubmitAsync(pluginTypeId, stepId, answers, context, bound, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        public Task ActionEndedAsync(Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
            inner.ActionEndedAsync(instanceId, actionId, flowId, reason, cancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
    }

    private static async Task FailsAtItsDeadline(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(HangGuard));
        finished.Should().BeSameAs(task, "the call has to end at its deadline and not hang");
        task.IsFaulted.Should().BeTrue("the call has to fail at its deadline");
        task.Exception!.InnerException.Should().BeOfType<TimeoutException>();
    }

    private static PluginEgressGate NewGate(Guid subjectId) =>
        new(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
            TypeId, subjectId, null, NullLogger.Instance, new OpenEgressAlerts(), null, 4096);

    private static ConfigFlowContext ConfigContext(IPluginHostServices? host = null) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginTypeId = TypeId,
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = host ?? PoolHostFakes.Create().Host,
    };

    private static RepairFlowContext RepairContext(Guid instanceId, IPluginHostServices? host = null) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        RepairFlowId = "repair",
        IssueId = Guid.NewGuid(),
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = host ?? PoolHostFakes.Create().Host,
    };

    private static InstanceActionContext ActionContext(Guid instanceId, IPluginHostServices? host = null) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        ActionId = "action",
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = host ?? PoolHostFakes.Create().Host,
    };

    private sealed class FlowRig : IAsyncDisposable
    {
        private FlowRig(ScopeRig scope, FlowScript script)
        {
            Scope = scope;
            Script = script;
            Path = scope.NewAssembly([1, 2, 3]);
            Instances = Substitute.For<IPluginInstanceManager>();
            Registry = PooledFactories.EmptyRegistry(scope.Time);
            var replicas = Substitute.For<IPoolReplicas>();
            Type = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas, scope.Launches), new PooledBindings(), scope.Time, assignments: scope.Assignments)
                .Create(TypeId, "1.0.0", Path, PooledFactories.MinimalDeclaration);
            Registry.TryRegister(Type, PluginFactoryOrigin.HotNativeInstall, "1.0.0");
            Pooled = new PooledPluginFlows(scope.Scopes, Instances, Registry, scope.Time, NullLogger<PooledPluginFlows>.Instance);
        }

        public ScopeRig Scope { get; }

        public FlowScript Script { get; }

        public string Path { get; }

        public IPluginInstanceManager Instances { get; }

        public PluginRegistry Registry { get; }

        public PooledPluginFactory Type { get; }

        public PooledPluginFlows Pooled { get; }

        public GuardedFlows Flows => new(Pooled);

        public InProcessPluginFlows InProcess => new(Registry, Instances);

        public static async Task<FlowRig> StartAsync(ScopeSource source)
        {
            var script = new FlowScript();
            return new FlowRig(await ScopeRig.StartAsync(source, script.Register), script);
        }

        public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
            ConfigFlowContext context, Guid? subject = null, TimeSpan? bound = null, CancellationToken cancellationToken = default) =>
            Flows.ConfigSubmitAsync(Type, "step", Answers, context, subject ?? Guid.NewGuid(), bound ?? TimeSpan.FromSeconds(30), cancellationToken);

        public PooledPlugin UnstartedPlugin(Guid instanceId, string assemblyPath = "/plugins/fixture.dll")
        {
            var replicas = Substitute.For<IPoolReplicas>();
            return new PooledPlugin(
                instanceId,
                TypeId,
                assemblyPath,
                null,
                PooledFactories.MinimalDeclaration,
                InertTypeVerification.Instance,
                PooledFactories.Hashes,
                InertFileOffers.Instance,
                new Dictionary<string, string>(),
                PoolHostFakes.Create().Host,
                replicas,
                FixedPoolAssignments.Placing(TypeId),
                new PoolCalls(() => replicas, Scope.Launches),
                new PooledBindings(),
                TimeProvider.System,
                PooledEgressParts.WithoutGates,
                NullLoggerFactory.Instance,
                TimeSpan.FromSeconds(3),
                PooledTestBudgets.Defaults,
                new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                10_000);
        }

        public void Serve(Guid instanceId, string assemblyPath = "/plugins/fixture.dll")
        {
            var plugin = UnstartedPlugin(instanceId, assemblyPath);
            Instances.GetPlugin(instanceId).Returns(plugin);
        }

        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private sealed class FlowScript
    {
        private readonly ConcurrentDictionary<string, Func<object, CancellationToken, Task<object>>> handlers = new();
        private readonly ConcurrentQueue<(string Target, object Request)> requests = new();

        public void On<TRequest, TResponse>(string target, Func<TRequest, TResponse> handler)
            where TRequest : notnull
            where TResponse : notnull =>
            On<TRequest, TResponse>(target, (request, _) => Task.FromResult(handler(request)));

        public void On<TRequest, TResponse>(string target, Func<TRequest, CancellationToken, Task<TResponse>> handler)
            where TRequest : notnull
            where TResponse : notnull =>
            handlers[target] = async (request, token) => await handler((TRequest)request, token);

        public IReadOnlyList<TRequest> Requests<TRequest>(string target) =>
            requests.Where(entry => entry.Target == target).Select(entry => (TRequest)entry.Request).ToList();

        public void Register(PoolSession session)
        {
            var json = PoolPluginJson.Default;
            var empty = PoolProtocolJson.Default.PoolEmpty;
            session.Handle(FlowTargets.ConfigStart, empty, json.FlowStepAnswer, (request, _, token) => Run<FlowStepAnswer>(FlowTargets.ConfigStart, request, token));
            session.Handle(FlowTargets.ConfigSubmit, json.ConfigSubmitRequest, json.FlowResultWire, (request, _, token) => Run<FlowResultWire>(FlowTargets.ConfigSubmit, request, token));
            session.Handle(FlowTargets.ConfigEnded, json.FlowEndedRequest, empty, (request, _, token) => Run<PoolEmpty>(FlowTargets.ConfigEnded, request, token));
            session.Handle(FlowTargets.RepairStart, json.RepairStartRequest, json.FlowStepAnswer, (request, _, token) => Run<FlowStepAnswer>(FlowTargets.RepairStart, request, token));
            session.Handle(FlowTargets.RepairSubmit, json.RepairSubmitRequest, json.FlowResultWire, (request, _, token) => Run<FlowResultWire>(FlowTargets.RepairSubmit, request, token));
            session.Handle(FlowTargets.ActionSubmit, json.ActionSubmitRequest, json.FlowResultWire, (request, _, token) => Run<FlowResultWire>(FlowTargets.ActionSubmit, request, token));
        }

        private async Task<TResponse> Run<TResponse>(string target, object request, CancellationToken token)
        {
            requests.Enqueue((target, request));
            if (!handlers.TryGetValue(target, out var handler))
            {
                throw new PoolCallException(PluginCallCodes.PluginFailed, $"The script has no handler for {target}.");
            }

            return (TResponse)await handler(request, token);
        }
    }

    private sealed class InstanceRig : IAsyncDisposable
    {
        private InstanceRig(InstanceCapabilities capabilities, InstanceMenu menu)
        {
            Caller = new ScriptedCaller(capabilities, menu);
            var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, Caller, CancellationToken.None);
            var replicas = new FixedReplicas(replica);
            Plugin = new PooledPlugin(
                Guid.NewGuid(),
                TypeId,
                PoolFixtureAssemblies.PathOf("PluginForPool"),
                null,
                PooledFactories.MinimalDeclaration,
                InertTypeVerification.Instance,
                PooledFactories.Hashes,
                InertFileOffers.Instance,
                new Dictionary<string, string>(),
                PoolHostFakes.Create().Host,
                replicas,
                FixedPoolAssignments.Placing(TypeId),
                new PoolCalls(() => replicas, TestPoolLaunches.Child()),
                new PooledBindings(),
                TimeProvider.System,
                PooledEgressParts.WithoutGates,
                NullLoggerFactory.Instance,
                TimeSpan.FromSeconds(3),
                PooledTestBudgets.Defaults,
                new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                10_000);
        }

        public ScriptedCaller Caller { get; }

        public PooledPlugin Plugin { get; }

        public static async Task<InstanceRig> StartAsync(string[] contracts, InstanceMenu menu)
        {
            var rig = new InstanceRig(new InstanceCapabilities(contracts, new InstanceFacts(null, null, null, null, null, null)), menu);
            await rig.Plugin.StartAsync(CancellationToken.None);
            return rig;
        }

        public async ValueTask DisposeAsync()
        {
            await Plugin.DisposeAsync();
        }
    }

    private sealed class ScriptedCaller(InstanceCapabilities capabilities, InstanceMenu menu) : IPoolCaller
    {
        private readonly ConcurrentDictionary<string, Func<object, object>> handlers = new();
        private readonly ConcurrentQueue<(string Target, object Request, string? Owner)> calls = new();

        public void On<TRequest, TResponse>(string target, Func<TRequest, TResponse> handler)
            where TRequest : notnull
            where TResponse : notnull =>
            handlers[target] = request => handler((TRequest)request);

        public IReadOnlyList<TRequest> Requests<TRequest>(string target) =>
            calls.Where(entry => entry.Target == target).Select(entry => (TRequest)entry.Request).ToList();

        public string? OwnerOf(string target) => calls.Single(entry => entry.Target == target).Owner;

        public int CountOf(string target) => calls.Count(entry => entry.Target == target);

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            calls.Enqueue((target, request!, options.Owner));
            object reply;
            switch (target)
            {
                case LifecycleTargets.Create:
                    reply = new CreateInstanceResponse(capabilities);
                    break;
                case LifecycleTargets.Start:
                    reply = new StartInstanceResponse(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), menu);
                    break;
                case LifecycleTargets.Menu:
                    reply = menu;
                    break;
                default:
                    if (handlers.TryGetValue(target, out var handler))
                    {
                        try
                        {
                            reply = handler(request!);
                        }
                        catch (PoolCallException exception)
                        {
                            return Task.FromException<TResponse>(exception);
                        }
                    }
                    else
                    {
                        reply = new PoolEmpty();
                    }

                    break;
            }

            return Task.FromResult((TResponse)reply);
        }
    }

    private sealed class FixedReplicas(PoolReplica replica) : IPoolReplicas
    {
        public void Abandon(PoolReplicaId replicaId, string reason)
        {
        }

        public PoolReplica? TryGetLocal(string poolId) => replica;

        public PoolReplica? Find(PoolReplicaId replicaId) =>
            replica.ReplicaId == replicaId && !replica.Lost.IsCancellationRequested ? replica : null;

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Task.FromResult(replica);
    }

    [Fact]
    public async Task A_submit_of_a_type_in_the_default_pool_answers_retry_at_its_deadline_while_the_pool_is_not_published()
    {
        await using var rig = await FlowRig.StartAsync(ScopeSource.Launched);
        await rig.Scope.LoseReplicaAsync();
        var bound = TimeSpan.FromSeconds(40);
        var deadline = PooledDeadlines.Over(bound);
        var before = rig.Scope.Time.CreatedCount(deadline);

        var submit = rig.ConfigSubmitAsync(ConfigContext(), bound: bound);
        await rig.Scope.Time.WaitForTimerAsync(deadline, before + 1);
        submit.IsCompleted.Should().BeFalse();
        rig.Scope.Time.Advance(deadline);

        var answer = await submit.WaitAsync(HangGuard);

        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>();
        rig.Scope.Opened.Should().BeEmpty();
    }
}

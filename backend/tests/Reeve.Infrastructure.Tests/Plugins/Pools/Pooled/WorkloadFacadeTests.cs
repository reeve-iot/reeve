using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class WorkloadFacadeTests
{
    private const string Secret = "secret-payload";

    private const string BackgroundDone = "background-done";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly PoolSessionOptions QuietSession = new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };
    private static readonly Guid Correlation = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid TargetId = Guid.Parse("88888888-8888-8888-8888-888888888888");

    [Fact]
    public async Task A_command_reaches_the_sender_with_the_same_json_and_the_dispatch_comes_back()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var expires = new DateTimeOffset(2026, 7, 8, 9, 10, 11, TimeSpan.FromMinutes(330));
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send"), ("facade-arg", Args(payload: Secret, expires: expires)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        AdapterCommand? received = null;
        var dispatch = new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 3, 2, 1);
        sender.SendAdapterCommandAsync("bridge", Arg.Do<AdapterCommand>(command => received = command), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(dispatch));

        await instance.Plugin.StartAsync(CancellationToken.None);

        received.Should().Be(new AdapterCommand("scan", Correlation, Secret, expires));
        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(dispatch, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_failing_command_never_carries_its_payload_or_workload_id_into_the_log_or_the_plugin_exception()
    {
        const string workloadId = "wl-7f3a9c";
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send"), ("facade-arg", Args(payload: Secret, workloadId: workloadId)));
        Grant<IWorkloadCommandSender>(instance)
            .SendAdapterCommandAsync(workloadId, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<WorkloadCommandDispatch>(new IOException("down")));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Json.Should().NotContain(Secret).And.NotContain(workloadId);
        var logged = rig.BackendLog.Logged.ToList();
        logged.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        logged.Select(entry => entry.Message + entry.Exception).Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal) || text.Contains(workloadId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_awaited_command_passes_its_timeout_and_returns_the_adapter_response()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(payload: "{}", timeoutMs: 45_000)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        var response = new AdapterCommandResponse(Correlation, true, null, null, "{\"ok\":1}", 12.5);
        var result = WorkloadCommandAwaitResult.Completed(response);
        sender.SendAdapterCommandAndAwaitAsync("bridge", Arg.Any<AdapterCommand>(), TimeSpan.FromSeconds(45), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));

        await instance.Plugin.StartAsync(CancellationToken.None);

        await sender.Received(1).SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45), Arg.Any<CancellationToken>());
        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task An_awaited_command_that_times_out_in_the_backend_reports_the_timeout_outcome()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(timeoutMs: 45_000)));
        Grant<IWorkloadCommandSender>(instance)
            .SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadCommandAwaitResult.Timeout));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(WorkloadCommandAwaitResult.Timeout, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task An_awaited_command_outlives_the_ordinary_call_deadline_up_to_timeout_plus_margin()
    {
        await using var rig = await PooledRig.StartAsync(QuietSession);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(timeoutMs: 45_000, background: true)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        var pending = HoldAwaitedCommand(sender, out var entered);
        var result = WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Correlation, true));
        var done = probe.WaitForLineAsync(BackgroundDone);

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await EnteredAsync(entered, done, probe, "the backend sender to receive the awaited command");
            AdvanceBoth(rig, AwaitDeadline - TimeSpan.FromMilliseconds(1));
            pending.TrySetResult(result);
            await DoneAsync(done, probe, "the plugin to receive the result of the awaited command");
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe)[^1];
        outcome.Failed.Should().BeFalse("the probe holds: {0}", string.Join(" | ", probe.Lines()));
        outcome.Json.Should().Be(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task An_awaited_command_whose_backend_never_answers_fails_at_timeout_plus_margin()
    {
        await using var rig = await PooledRig.StartAsync(QuietSession);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(timeoutMs: 45_000, background: true)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        var pending = HoldAwaitedCommand(sender, out var entered);
        var done = probe.WaitForLineAsync(BackgroundDone);

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await EnteredAsync(entered, done, probe, "the backend sender to receive the awaited command");
            AdvanceBoth(rig, AwaitDeadline);
            await DoneAsync(done, probe, "the plugin call to fail at the deadline");
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe)[^1];
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(TimeoutException));
    }

    [Fact]
    public async Task A_catch_up_outlives_the_ordinary_call_deadline_up_to_timeout_plus_margin()
    {
        await using var rig = await PooledRig.StartAsync(QuietSession);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "observation.catch-up"), ("facade-arg", Args(timeoutMs: 45_000, instance: TargetId, background: true)));
        var view = Grant<IWorkloadObservationView>(instance);
        var pending = HoldCatchUp(view, out var entered);
        var caught = new ObservationFreshness(ObservationAvailability.Replicated, true, TimeSpan.FromSeconds(2), false);
        var done = probe.WaitForLineAsync(BackgroundDone);

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await EnteredAsync(entered, done, probe, "the backend view to receive the catch-up");
            AdvanceBoth(rig, AwaitDeadline - TimeSpan.FromMilliseconds(1));
            pending.TrySetResult(caught);
            await DoneAsync(done, probe, "the plugin to receive the catch-up freshness");
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe)[^1];
        outcome.Failed.Should().BeFalse("the probe holds: {0}", string.Join(" | ", probe.Lines()));
        outcome.Json.Should().Be(JsonSerializer.Serialize(caught, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_catch_up_whose_backend_never_answers_fails_at_timeout_plus_margin()
    {
        await using var rig = await PooledRig.StartAsync(QuietSession);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "observation.catch-up"), ("facade-arg", Args(timeoutMs: 45_000, instance: TargetId, background: true)));
        var view = Grant<IWorkloadObservationView>(instance);
        var pending = HoldCatchUp(view, out var entered);
        var done = probe.WaitForLineAsync(BackgroundDone);

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await EnteredAsync(entered, done, probe, "the backend view to receive the catch-up");
            AdvanceBoth(rig, AwaitDeadline);
            await DoneAsync(done, probe, "the plugin catch-up to fail at the deadline");
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe)[^1];
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(TimeoutException));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(int.MaxValue + 1L)]
    public async Task A_send_await_timeout_that_is_not_positive_or_too_long_is_refused_before_any_call(long timeoutMs)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(timeoutMs: timeoutMs)));
        var sender = Grant<IWorkloadCommandSender>(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(ArgumentOutOfRangeException));
        rig.PoolCalls.CountOf(WorkloadTargets.SendAwait).Should().Be(0);
        await sender.DidNotReceiveWithAnyArgs().SendAdapterCommandAndAwaitAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(-1L, 0L)]
    [InlineData(-5L, 0L)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue + 1L, int.MaxValue)]
    public async Task A_catch_up_timeout_outside_the_wire_range_is_clamped_like_the_in_process_view_takes_it(long timeoutMs, long expectedMs)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "observation.catch-up"), ("facade-arg", Args(timeoutMs: timeoutMs, instance: TargetId)));
        var view = Grant<IWorkloadObservationView>(instance);
        var behind = new ObservationFreshness(ObservationAvailability.Replicated, false, TimeSpan.FromSeconds(3), true);
        view.CatchUpAsync(TargetId, TimeSpan.FromMilliseconds(expectedMs), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(behind));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse(outcome.Json);
        outcome.Json.Should().Be(JsonSerializer.Serialize(behind, JsonSerializerOptions.Web));
        await view.Received(1).CatchUpAsync(TargetId, TimeSpan.FromMilliseconds(expectedMs), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_command_too_large_for_one_call_is_refused_as_an_argument_exception_and_never_reaches_the_backend()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "workloads.send,workloads.send-await"),
            ("facade-arg", Args(oversize: true, timeoutMs: 5_000)));
        var sender = Grant<IWorkloadCommandSender>(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(2);
        outcomes.Should().OnlyContain(outcome => outcome.Failed);
        outcomes.Select(outcome => outcome.Field("type")).Should().OnlyContain(type => type == nameof(ArgumentException), "the plugin saw {0}", string.Join(" | ", outcomes.Select(outcome => outcome.Json)));
        outcomes.Select(outcome => outcome.Field("message")).Should().OnlyContain(message => message!.Contains("host.workloads.send") && !message.Contains("xxxx"));
        sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Session_ownership_and_the_workload_host_come_back_as_answered()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.ownership,workloads.endpoint"), ("facade-arg", Args()));
        Grant<IWorkloadCommandSender>(instance).GetSessionOwnershipAsync("bridge", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(WorkloadSessionOwnership.Remote));
        Grant<IWorkloadEndpointResolver>(instance).TryResolveWorkloadHostAsync("bridge", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("bridge.workloads.svc"));
        var absentProbe = rig.NewProbe();
        var absent = rig.NewInstance(("probe", absentProbe.Path), ("facade", "workloads.endpoint"), ("facade-arg", Args()));
        Grant<IWorkloadEndpointResolver>(absent).TryResolveWorkloadHostAsync("bridge", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        await instance.Plugin.StartAsync(CancellationToken.None);
        await absent.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(2);
        outcomes.Should().OnlyContain(outcome => !outcome.Failed);
        outcomes[0].Json.Should().Be(JsonSerializer.Serialize(WorkloadSessionOwnership.Remote, JsonSerializerOptions.Web));
        outcomes[1].Json.Should().Be("{\"host\":\"bridge.workloads.svc\"}");
        var missing = FacadeOutcome.Of(absentProbe).Should().ContainSingle().Which;
        missing.Failed.Should().BeFalse();
        missing.Json.Should().Be("{\"host\":null}");
    }

    [Theory]
    [InlineData(WorkloadSessionOwnership.Remote, WorkloadSessionOwnership.Local)]
    [InlineData(WorkloadSessionOwnership.Local, WorkloadSessionOwnership.Local)]
    [InlineData(WorkloadSessionOwnership.NoSession, WorkloadSessionOwnership.NoSession)]
    [InlineData(WorkloadSessionOwnership.Unknown, WorkloadSessionOwnership.Unknown)]
    [InlineData(WorkloadSessionOwnership.NoTarget, WorkloadSessionOwnership.NoTarget)]
    public async Task A_single_copy_owner_is_told_local_whenever_any_backend_holds_the_session(
        WorkloadSessionOwnership asked, WorkloadSessionOwnership told)
    {
        await using var rig = await PooledRig.StartAsync(poolHostRule: RuleOf(clustered: true, DefaultPoolLaunch.None));

        (await OwnershipSeenAsync(rig, asked)).Should().Be(told);
    }

    [Theory]
    [InlineData(false, DefaultPoolLaunch.None)]
    [InlineData(true, DefaultPoolLaunch.Child)]
    public async Task An_owner_on_one_backend_or_in_the_launched_default_pool_is_told_what_the_sender_answered(
        bool clustered, DefaultPoolLaunch launch)
    {
        await using var rig = await PooledRig.StartAsync(poolHostRule: RuleOf(clustered, launch));

        (await OwnershipSeenAsync(rig, WorkloadSessionOwnership.Remote)).Should().Be(WorkloadSessionOwnership.Remote);
    }

    [Fact]
    public async Task An_in_process_owner_type_is_told_what_the_sender_answered_on_a_cluster()
    {
        var inProcess = Substitute.For<IPluginFactory>();
        inProcess.PluginTypeId.Returns(PooledRig.FixtureTypeId);
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        registry.TryRegister(inProcess, PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        await using var rig = await PooledRig.StartAsync(poolHostRule: RuleOf(clustered: true, DefaultPoolLaunch.None, new FixedPoolAssignments()), registry: registry);

        (await OwnershipSeenAsync(rig, WorkloadSessionOwnership.Remote)).Should().Be(WorkloadSessionOwnership.Remote);
    }

    [Fact]
    public async Task Freshness_catch_up_and_checkpoint_reach_the_view()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "observation.freshness,observation.catch-up,observation.checkpoint"),
            ("facade-arg", Args(timeoutMs: 7_000, instance: TargetId)));
        var view = Grant<IWorkloadObservationView>(instance);
        var fresh = new ObservationFreshness(ObservationAvailability.Local, true, null, false);
        var behind = new ObservationFreshness(ObservationAvailability.Replicated, false, TimeSpan.FromSeconds(3), true);
        view.GetFreshnessAsync(TargetId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(fresh));
        view.CatchUpAsync(TargetId, TimeSpan.FromSeconds(7), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(behind));
        view.RequestCheckpointAsync(TargetId, Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(3);
        outcomes.Should().OnlyContain(outcome => !outcome.Failed);
        outcomes[0].Json.Should().Be(JsonSerializer.Serialize(fresh, JsonSerializerOptions.Web));
        outcomes[1].Json.Should().Be(JsonSerializer.Serialize(behind, JsonSerializerOptions.Web));
        outcomes[2].Json.Should().Be("\"requested\"");
        await view.Received(1).CatchUpAsync(TargetId, TimeSpan.FromSeconds(7), Arg.Any<CancellationToken>());
        await view.Received(1).RequestCheckpointAsync(TargetId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_without_workloads_command_gets_null_for_the_sender_and_the_view_and_still_resolves_endpoints()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.has,workloads.endpoint"), ("facade-arg", Args()));
        Grant<IWorkloadEndpointResolver>(instance).TryResolveWorkloadHostAsync("bridge", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("bridge.workloads.svc"));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(2);
        outcomes[0].Json.Should().Be("{\"sender\":false,\"view\":false,\"resolver\":true}");
        outcomes[1].Json.Should().Be("{\"host\":\"bridge.workloads.svc\"}");
    }

    private static TimeSpan AwaitDeadline => TimeSpan.FromSeconds(45) + PoolHostServices.TimedCallMargin;

    private static void AdvanceBoth(PooledRig rig, TimeSpan by)
    {
        rig.Time.Advance(by);
        rig.Pair.TimeB.Advance(by);
    }

    private static TaskCompletionSource<WorkloadCommandAwaitResult> HoldAwaitedCommand(IWorkloadCommandSender sender, out TaskCompletionSource entered)
    {
        var pending = new TaskCompletionSource<WorkloadCommandAwaitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entered = signal;
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                signal.TrySetResult();
                return pending.Task;
            });
        return pending;
    }

    private static TaskCompletionSource<ObservationFreshness> HoldCatchUp(IWorkloadObservationView view, out TaskCompletionSource entered)
    {
        var pending = new TaskCompletionSource<ObservationFreshness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entered = signal;
        view.CatchUpAsync(Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                signal.TrySetResult();
                return new ValueTask<ObservationFreshness>(pending.Task);
            });
        return pending;
    }

    private static async Task EnteredAsync(TaskCompletionSource entered, Task done, Reeve.Tests.Shared.ProbeFile probe, string waitedFor)
    {
        Task first;
        try
        {
            first = await Task.WhenAny(entered.Task, done).WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}; the probe holds: {ProbeText(probe)}");
        }

        if (first != entered.Task)
        {
            throw new InvalidOperationException($"The fixture plugin finished before {waitedFor}; the probe holds: {ProbeText(probe)}");
        }
    }

    private static async Task DoneAsync(Task done, Reeve.Tests.Shared.ProbeFile probe, string waitedFor)
    {
        try
        {
            await done.WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}; the probe holds: {ProbeText(probe)}");
        }
    }

    private static string ProbeText(Reeve.Tests.Shared.ProbeFile probe) => string.Join(" | ", probe.Lines());

    private static IPoolHostRule RuleOf(bool clustered, DefaultPoolLaunch launch, FixedPoolAssignments? assignments = null)
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        return new PoolHostRule(coordination, TestPoolLaunches.Of(launch), Substitute.For<IPoolReplicas>(), assignments ?? FixedPoolAssignments.Placing(FixedPoolAssignments.FixtureTypeIds));
    }

    private static async Task<WorkloadSessionOwnership> OwnershipSeenAsync(PooledRig rig, WorkloadSessionOwnership answered)
    {
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.ownership"), ("facade-arg", Args()));
        Grant<IWorkloadCommandSender>(instance).GetSessionOwnershipAsync("bridge", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(answered));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        return JsonSerializer.Deserialize<WorkloadSessionOwnership>(outcome.Json, JsonSerializerOptions.Web);
    }

    private static string Args(string? payload = "{}", bool oversize = false, long timeoutMs = 0, Guid? instance = null, bool background = false, string workloadId = "bridge", DateTimeOffset? expires = null) =>
        JsonSerializer.Serialize(
            new { workloadId, kind = "scan", correlation = Correlation, payload, oversize, timeoutMs, instance = instance ?? Guid.Empty, background, expiresAt = expires },
            JsonSerializerOptions.Web);

    private static T Grant<T>(PooledRig.RigInstance instance)
        where T : class
    {
        var facade = Substitute.For<T>();
        instance.Host.Has<T>().Returns(true);
        instance.Host.TryGet<T>().Returns(facade);
        return facade;
    }
}

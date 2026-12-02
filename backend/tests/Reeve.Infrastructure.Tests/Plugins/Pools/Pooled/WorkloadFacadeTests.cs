using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class WorkloadFacadeTests
{
    private const string Secret = "secret-payload";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly PoolSessionOptions QuietSession = new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };
    private static readonly Guid Correlation = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid TargetId = Guid.Parse("88888888-8888-8888-8888-888888888888");

    [Fact]
    public async Task A_command_reaches_the_sender_with_the_same_json_and_the_dispatch_comes_back()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send"), ("facade-arg", Args(payload: Secret)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        AdapterCommand? received = null;
        var dispatch = new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 3, 2, 1);
        sender.SendAdapterCommandAsync("bridge", Arg.Do<AdapterCommand>(command => received = command), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(dispatch));

        await instance.Plugin.StartAsync(CancellationToken.None);

        received.Should().Be(new AdapterCommand("scan", Correlation, Secret));
        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(dispatch, JsonSerializerOptions.Web));
        rig.BackendLog.Logged.Select(entry => entry.Message + entry.Exception).Should().NotContain(text => text.Contains(Secret) || text.Contains("bridge"));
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
    public async Task An_awaited_command_outlives_the_ordinary_call_deadline()
    {
        await using var rig = await PooledRig.StartAsync(QuietSession);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "workloads.send-await"), ("facade-arg", Args(timeoutMs: 45_000, background: true)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        var pending = HoldAwaitedCommand(sender, out var entered);
        var result = WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Correlation, true));

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await entered.Task.WaitAsync(Guard);
            AdvanceBoth(rig, TimeSpan.FromSeconds(40));
            pending.TrySetResult(result);
            await AwaitDoneAsync(probe);
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe).Last();
        outcome.Failed.Should().BeFalse();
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

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            await entered.Task.WaitAsync(Guard);
            AdvanceBoth(rig, TimeSpan.FromSeconds(45) + PoolHostServices.TimedCallMargin);
            await AwaitDoneAsync(probe);
        }
        finally
        {
            pending.TrySetCanceled();
        }

        var outcome = FacadeOutcome.Of(probe).Last();
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(TimeoutException));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(int.MaxValue + 1L)]
    public async Task A_timeout_that_is_not_positive_or_too_long_is_refused_before_any_call(long timeoutMs)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "workloads.send-await,observation.catch-up"),
            ("facade-arg", Args(timeoutMs: timeoutMs, instance: TargetId)));
        var sender = Grant<IWorkloadCommandSender>(instance);
        var view = Grant<IWorkloadObservationView>(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(2);
        outcomes.Should().OnlyContain(outcome => outcome.Failed);
        outcomes.Select(outcome => outcome.Field("type")).Should().OnlyContain(type => type == nameof(ArgumentOutOfRangeException));
        rig.PoolCalls.CountOf(HostTargets.WorkloadsSendAwait).Should().Be(0);
        rig.PoolCalls.CountOf(HostTargets.ObservationCatchUp).Should().Be(0);
        await sender.DidNotReceiveWithAnyArgs().SendAdapterCommandAndAwaitAsync(default!, default!, default, default);
        await view.DidNotReceiveWithAnyArgs().CatchUpAsync(default, default, default);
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
        outcomes.Should().OnlyContain(outcome => !outcome.Failed);
        outcomes[0].Json.Should().Be(JsonSerializer.Serialize(WorkloadSessionOwnership.Remote, JsonSerializerOptions.Web));
        outcomes[1].Json.Should().Be("{\"host\":\"bridge.workloads.svc\"}");
        var missing = FacadeOutcome.Of(absentProbe).Should().ContainSingle().Which;
        missing.Failed.Should().BeFalse();
        missing.Json.Should().Be("{\"host\":null}");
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

    private static async Task AwaitDoneAsync(Reeve.Tests.Shared.ProbeFile probe)
    {
        try
        {
            await probe.WaitForLineAsync("background-done");
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The fixture plugin never finished its awaited command within {Guard.TotalSeconds:0} s; its probe holds: {string.Join(" | ", probe.Lines())}");
        }
    }

    private static string Args(string? payload = "{}", bool oversize = false, long timeoutMs = 0, Guid? instance = null, bool background = false) =>
        JsonSerializer.Serialize(
            new { workloadId = "bridge", kind = "scan", correlation = Correlation, payload, oversize, timeoutMs, instance = instance ?? Guid.Empty, background },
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

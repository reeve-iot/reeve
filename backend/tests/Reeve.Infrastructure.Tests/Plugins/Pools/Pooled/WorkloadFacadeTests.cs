using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class WorkloadFacadeTests
{
    private const string Secret = "secret-payload";
    private const string WorkloadId = "wl-7f3a9c";
    private const string TypeId = "fixture.plugin";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly Guid Correlation = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid TargetId = Guid.Parse("88888888-8888-8888-8888-888888888888");

    [Fact]
    public async Task A_command_reaches_the_sender_with_the_same_json_and_the_dispatch_comes_back()
    {
        await using var rig = await Rig.StartAsync();
        var expires = new DateTimeOffset(2026, 7, 8, 9, 10, 11, TimeSpan.FromMinutes(330));
        AdapterCommand? received = null;
        var dispatch = new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 3, 2, 1);
        rig.Sender.SendAdapterCommandAsync("bridge", Arg.Do<AdapterCommand>(command => received = command), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(dispatch));

        var answer = await rig.Facade.Sender.SendAdapterCommandAsync("bridge", new AdapterCommand("scan", Correlation, Secret, expires)).AsTask().WaitAsync(Guard);

        received.Should().Be(new AdapterCommand("scan", Correlation, Secret, expires));
        answer.Should().Be(dispatch);
    }

    [Fact]
    public async Task A_failing_command_never_carries_its_payload_or_workload_id_into_the_log_or_the_plugin_exception()
    {
        await using var rig = await Rig.StartAsync();
        rig.Sender.SendAdapterCommandAsync(WorkloadId, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<WorkloadCommandDispatch>(new IOException("down")));

        var failure = await rig.Facade.Sender.Invoking(sender => sender.SendAdapterCommandAsync(WorkloadId, new AdapterCommand("scan", Correlation, Secret)).AsTask().WaitAsync(Guard))
            .Should().ThrowAsync<HostCallFailedException>();

        failure.Which.ToString().Should().NotContain(Secret).And.NotContain(WorkloadId);
        var logged = rig.Log.Entries;
        logged.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        logged.Select(entry => entry.Message).Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal) || text.Contains(WorkloadId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_awaited_command_passes_its_timeout_and_returns_the_adapter_response()
    {
        await using var rig = await Rig.StartAsync();
        var response = new AdapterCommandResponse(Correlation, true, null, null, "{\"ok\":1}", 12.5);
        var result = WorkloadCommandAwaitResult.Completed(response);
        rig.Sender.SendAdapterCommandAndAwaitAsync("bridge", Arg.Any<AdapterCommand>(), TimeSpan.FromSeconds(45), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));

        var answer = await rig.Facade.Sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45)).WaitAsync(Guard);

        answer.Should().Be(result);
        await rig.Sender.Received(1).SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_awaited_command_that_times_out_in_the_backend_reports_the_timeout_outcome()
    {
        await using var rig = await Rig.StartAsync();
        rig.Sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadCommandAwaitResult.Timeout));

        var answer = await rig.Facade.Sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45)).WaitAsync(Guard);

        answer.Should().Be(WorkloadCommandAwaitResult.Timeout);
    }

    [Fact]
    public async Task An_awaited_command_outlives_the_ordinary_call_deadline_up_to_timeout_plus_margin()
    {
        await using var rig = await Rig.StartAsync();
        var pending = HoldAwaitedCommand(rig.Sender, out var entered);
        var result = WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Correlation, true));

        try
        {
            var call = rig.Facade.Sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45));
            await entered.Task.WaitAsync(Guard);
            rig.AdvanceBoth(AwaitDeadline - TimeSpan.FromMilliseconds(1));
            pending.TrySetResult(result);

            (await call.WaitAsync(Guard)).Should().Be(result);
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [Fact]
    public async Task An_awaited_command_whose_backend_never_answers_fails_at_timeout_plus_margin()
    {
        await using var rig = await Rig.StartAsync();
        var pending = HoldAwaitedCommand(rig.Sender, out var entered);

        try
        {
            var call = rig.Facade.Sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromSeconds(45));
            await entered.Task.WaitAsync(Guard);
            rig.AdvanceBoth(AwaitDeadline);

            await call.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [Fact]
    public async Task A_catch_up_outlives_the_ordinary_call_deadline_up_to_timeout_plus_margin()
    {
        await using var rig = await Rig.StartAsync();
        var pending = HoldCatchUp(rig.View, out var entered);
        var caught = new ObservationFreshness(ObservationAvailability.Replicated, true, TimeSpan.FromSeconds(2), false);

        try
        {
            var call = rig.Facade.View.CatchUpAsync(TargetId, TimeSpan.FromSeconds(45)).AsTask();
            await entered.Task.WaitAsync(Guard);
            rig.AdvanceBoth(AwaitDeadline - TimeSpan.FromMilliseconds(1));
            pending.TrySetResult(caught);

            (await call.WaitAsync(Guard)).Should().Be(caught);
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [Fact]
    public async Task A_catch_up_whose_backend_never_answers_fails_at_timeout_plus_margin()
    {
        await using var rig = await Rig.StartAsync();
        var pending = HoldCatchUp(rig.View, out var entered);

        try
        {
            var call = rig.Facade.View.CatchUpAsync(TargetId, TimeSpan.FromSeconds(45)).AsTask();
            await entered.Task.WaitAsync(Guard);
            rig.AdvanceBoth(AwaitDeadline);

            await call.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(int.MaxValue + 1L)]
    public async Task A_send_await_timeout_that_is_not_positive_or_too_long_is_refused_before_any_call(long timeoutMs)
    {
        await using var rig = await Rig.StartAsync();

        await rig.Facade.Sender.Invoking(sender => sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("scan", Correlation, "{}"), TimeSpan.FromMilliseconds(timeoutMs)))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        await rig.Sender.DidNotReceiveWithAnyArgs().SendAdapterCommandAndAwaitAsync(default!, default!, default, default);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(-1L, 0L)]
    [InlineData(-5L, 0L)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue + 1L, int.MaxValue)]
    public async Task A_catch_up_timeout_outside_the_wire_range_is_clamped_like_the_in_process_view_takes_it(long timeoutMs, long expectedMs)
    {
        await using var rig = await Rig.StartAsync();
        var behind = new ObservationFreshness(ObservationAvailability.Replicated, false, TimeSpan.FromSeconds(3), true);
        rig.View.CatchUpAsync(TargetId, TimeSpan.FromMilliseconds(expectedMs), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(behind));

        var answer = await rig.Facade.View.CatchUpAsync(TargetId, TimeSpan.FromMilliseconds(timeoutMs)).AsTask().WaitAsync(Guard);

        answer.Should().Be(behind);
        await rig.View.Received(1).CatchUpAsync(TargetId, TimeSpan.FromMilliseconds(expectedMs), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Session_ownership_and_the_workload_host_come_back_as_answered()
    {
        await using var rig = await Rig.StartAsync();
        rig.Sender.GetSessionOwnershipAsync("bridge", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(WorkloadSessionOwnership.Remote));
        rig.Resolver.TryResolveWorkloadHostAsync("bridge", Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("bridge.workloads.svc"));
        rig.Resolver.TryResolveWorkloadHostAsync("absent", Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>(null));

        (await rig.Facade.Sender.GetSessionOwnershipAsync("bridge").AsTask().WaitAsync(Guard)).Should().Be(WorkloadSessionOwnership.Remote);
        (await rig.Facade.Resolver.TryResolveWorkloadHostAsync("bridge").WaitAsync(Guard)).Should().Be("bridge.workloads.svc");
        (await rig.Facade.Resolver.TryResolveWorkloadHostAsync("absent").WaitAsync(Guard)).Should().BeNull();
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
        await using var rig = await Rig.StartAsync(FixedPooledCopyRule.Never().SingleCopyFor(TypeId));
        rig.Sender.GetSessionOwnershipAsync("bridge", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(asked));

        (await rig.Facade.Sender.GetSessionOwnershipAsync("bridge").AsTask().WaitAsync(Guard)).Should().Be(told);
    }

    [Fact]
    public async Task An_owner_that_is_not_a_single_copy_is_told_what_the_sender_answered()
    {
        await using var rig = await Rig.StartAsync(FixedPooledCopyRule.Never());
        rig.Sender.GetSessionOwnershipAsync("bridge", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(WorkloadSessionOwnership.Remote));

        (await rig.Facade.Sender.GetSessionOwnershipAsync("bridge").AsTask().WaitAsync(Guard)).Should().Be(WorkloadSessionOwnership.Remote);
    }

    [Fact]
    public async Task Freshness_catch_up_and_checkpoint_reach_the_view()
    {
        await using var rig = await Rig.StartAsync();
        var fresh = new ObservationFreshness(ObservationAvailability.Local, true, null, false);
        var behind = new ObservationFreshness(ObservationAvailability.Replicated, false, TimeSpan.FromSeconds(3), true);
        rig.View.GetFreshnessAsync(TargetId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(fresh));
        rig.View.CatchUpAsync(TargetId, TimeSpan.FromSeconds(7), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(behind));
        rig.View.RequestCheckpointAsync(TargetId, Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        (await rig.Facade.View.GetFreshnessAsync(TargetId).AsTask().WaitAsync(Guard)).Should().Be(fresh);
        (await rig.Facade.View.CatchUpAsync(TargetId, TimeSpan.FromSeconds(7)).AsTask().WaitAsync(Guard)).Should().Be(behind);
        await rig.Facade.View.RequestCheckpointAsync(TargetId).AsTask().WaitAsync(Guard);

        await rig.View.Received(1).RequestCheckpointAsync(TargetId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_binding_that_holds_no_sender_refuses_the_call_as_not_granted()
    {
        await using var rig = await Rig.StartAsync(grantSender: false);

        var failure = await rig.Facade.Sender.Invoking(sender => sender.GetSessionOwnershipAsync("bridge").AsTask().WaitAsync(Guard))
            .Should().ThrowAsync<HostCallFailedException>();

        failure.Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
    }

    private static TimeSpan AwaitDeadline => TimeSpan.FromSeconds(45) + PoolHostServices.TimedCallMargin;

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

    private sealed record PoolFacade(IWorkloadCommandSender Sender, IWorkloadEndpointResolver Resolver, IWorkloadObservationView View);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly LoopbackPair pair = new();

        private Rig(IPooledCopyRule rule, bool grantSender)
        {
            var replicaId = PoolReplicaId.New();
            var bindings = new PooledBindings([], NullLogger<PooledBindings>.Instance);
            var host = Substitute.For<IPluginHostServices>();
            Sender = Substitute.For<IWorkloadCommandSender>();
            Resolver = Substitute.For<IWorkloadEndpointResolver>();
            View = Substitute.For<IWorkloadObservationView>();
            host.TryGet<IWorkloadCommandSender>().Returns(grantSender ? Sender : null);
            host.TryGet<IWorkloadEndpointResolver>().Returns(Resolver);
            host.TryGet<IWorkloadObservationView>().Returns(View);
            var binding = new PooledBinding(PooledBindingKind.Instance, TypeId, Guid.NewGuid(), replicaId, host);
            bindings.Bind(binding);
            new WorkloadHostEndpoints(NamedBindings.Only(bindings, new Typed<HostEndpoints>(Log)), rule).Register(pair.A, replicaId);
            var calls = new HostCalls(new HostCallIdentity(binding.SubjectId, binding.BindingId, PoolOwners.Instance(binding.SubjectId), false), pair.B);
            Facade = new PoolFacade(
                new PoolWorkloadCommandSender(binding.SubjectId, calls),
                new PoolWorkloadEndpointResolver(binding.SubjectId, calls),
                new PoolWorkloadObservationView(binding.SubjectId, calls));
        }

        public RecordingLogger Log { get; } = new();

        public IWorkloadCommandSender Sender { get; }

        public IWorkloadEndpointResolver Resolver { get; }

        public IWorkloadObservationView View { get; }

        public PoolFacade Facade { get; }

        public static async Task<Rig> StartAsync(IPooledCopyRule? rule = null, bool grantSender = true)
        {
            var rig = new Rig(rule ?? FixedPooledCopyRule.Never(), grantSender);
            await rig.pair.StartAsync();
            return rig;
        }

        public void AdvanceBoth(TimeSpan by)
        {
            pair.TimeA.Advance(by);
            pair.TimeB.Advance(by);
        }

        public ValueTask DisposeAsync() => pair.DisposeAsync();
    }

    private sealed class Typed<T>(RecordingLogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

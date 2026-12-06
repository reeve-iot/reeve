using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class LaneCallerContractTests : PluginInstanceManagerExitTestBase
{
    private ScriptedRowStore _rows = null!;
    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory)
        => _rows ??= new ScriptedRowStore();
    private PluginInstanceManager Manager(IPluginFactory? factory = null) => NewManager(factory ?? new StubFactory());

    [Fact]
    public async Task A_joiner_of_a_failed_start_throws_that_failure()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var owner = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var joiner = manager.StartInstanceAsync(id, default);
        read.Fail(new InvalidOperationException("row store failed"));
        (await owner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>();
        Func<Task> act = () => joiner;
        await act.Should().ThrowAsync<InvalidOperationException>().WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_live_joiner_does_not_throw_the_cancel_of_the_owners_caller()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid(); using var ownerCaller = new CancellationTokenSource();
        var owner = manager.StartInstanceWithResultAsync(id, ownerCaller.Token);
        var read = await _rows.NextReadAsync(); var joiner = manager.StartInstanceAsync(id, default);
        ownerCaller.Cancel(); read.Release(new PluginInstanceRow(TypeId, true, 1));
        (await owner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        await joiner.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_stop_during_host_stopping_receives_a_live_token()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new TokenPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1); _lifetime.Stop();
        await manager.StopAllAsync(default).WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(1); plugin.Cancelled.Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_cancel_wins_when_its_restart_is_superseded()
    {
        _rows = new ScriptedRowStore { Cooperative = false }; var manager = Manager(); var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(); var first = manager.RestartInstanceAsync(id, cts.Token);
        var read = await _rows.NextReadAsync(); var second = manager.RestartInstanceAsync(id, default); cts.Cancel();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        Func<Task> act = () => first; await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        (await _rows.NextReadAsync()).Release(null); await second.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task An_owner_cancel_wins_when_host_stopping_abandons_its_restart()
    {
        _rows = new ScriptedRowStore { Cooperative = false }; var manager = Manager(); var id = Guid.NewGuid();
        using var cts = new CancellationTokenSource(); var restart = manager.RestartInstanceAsync(id, cts.Token);
        var read = await _rows.NextReadAsync(); _lifetime.Stop(); cts.Cancel();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        Func<Task> act = () => restart; await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task Host_stopping_answers_refused_without_throwing()
    {
        var manager = Manager(); var id = Guid.NewGuid(); _lifetime.Stop();
        (await manager.StartInstanceWithResultAsync(id, default).WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Refused>();
    }

    [Fact]
    public async Task Superseded_restarts_return_normally()
    {
        _rows = new ScriptedRowStore { Cooperative = false }; var manager = Manager(); var id = Guid.NewGuid();
        var first = manager.RestartInstanceAsync(id, default); var read = await _rows.NextReadAsync();
        var second = manager.RestartInstanceAsync(id, default); read.Release(new PluginInstanceRow(TypeId, true, 1));
        await first.WaitAsync(ScriptedRowStore.Guard); (await _rows.NextReadAsync()).Release(null); await second.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_joiner_of_a_restart_refused_before_its_start_is_cancelled()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => WaitForGuard(entered, release, RefusalKind.LeaseLost));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin(); LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var restart = manager.RestartInstanceAsync(id, default); await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        var joiner = manager.StartInstanceWithResultAsync(id, default); release.TrySetResult(); plugin.ReleaseStop.TrySetResult();
        Func<Task> owner = () => restart; await owner.Should().ThrowAsync<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException>().WaitAsync(ScriptedRowStore.Guard);
        (await joiner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>(); _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_joiner_of_a_restart_with_disposal_failure_is_cancelled()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin { DisposeThrows = true };
        LaneHarness.RegisterRunning(manager, id, plugin, 1); var restart = manager.RestartInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard); var joiner = manager.StartInstanceWithResultAsync(id, default);
        plugin.ReleaseStop.TrySetResult(); Func<Task> owner = () => restart;
        await owner.Should().ThrowAsync<InvalidOperationException>().WaitAsync(ScriptedRowStore.Guard);
        (await joiner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        manager.IsInstanceRunning(id).Should().BeFalse(); _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_restart_of_a_stopped_faulted_instance_keeps_its_fault()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns<ValueTask<IAsyncDisposable>>(_ => throw new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException(RefusalKind.LeaseLost));
        var manager = Manager(); var id = Guid.NewGuid(); _records.SetFinal(id, TypeId, null, InstanceStatus.Faulted); SetFault(manager, id);
        var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Result.Should().BeOfType<CallResult.Refused>(); manager.GetHealthSnapshot(id).FaultedReason.Should().Be("earlier failure");
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task A_restart_cancelled_before_start_keeps_the_standing_fault()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => WaitForGuard(entered, release));
        var manager = Manager(); var id = Guid.NewGuid(); _records.SetFinal(id, TypeId, null, InstanceStatus.Faulted); SetFault(manager, id);
        using var cts = new CancellationTokenSource(); var restart = manager.RestartInstanceAsync(id, cts.Token); await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel(); release.TrySetResult(); Func<Task> act = () => restart;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        manager.GetHealthSnapshot(id).FaultedReason.Should().Be("earlier failure"); _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted); _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task An_unexpected_restart_guard_failure_faults_an_unknown_type()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard failed"));
        var manager = Manager(); var id = Guid.NewGuid(); var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Result.Should().BeOfType<CallResult.Failed>(); manager.GetHealthSnapshot(id).FaultedReason.Should().Be("guard failed");
        _records.Get(id).Should().BeNull();
        Occurrences(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unexpected_guard_failure_keeps_the_standing_fault_type()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard failed"));
        var manager = Manager(); var id = Guid.NewGuid(); SetFault(manager, id);
        var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Result.Should().BeOfType<CallResult.Failed>();
        manager.GetHealthSnapshot(id).PluginTypeId.Should().Be(TypeId);
        manager.GetHealthSnapshot(id).FaultedReason.Should().Be("guard failed");
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
        Occurrences(TypeId).Should().ContainSingle();
    }

    [Fact]
    public async Task An_unexpected_guard_failure_of_a_stopped_instance_faults_under_its_recorded_type()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard failed"));
        var manager = Manager(); var id = Guid.NewGuid();
        _records.SetFinal(id, TypeId, null, InstanceStatus.Stopped);

        var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Result.Should().BeOfType<CallResult.Failed>();
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
        Occurrences(TypeId).Should().ContainSingle();
        manager.GetHealthSnapshot(id).PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_guard_cancelled_by_host_stopping_neither_throws_nor_faults()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => WaitCancelled(_lifetime.ApplicationStopping, entered));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin(); LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var restart = manager.RestartInstanceAsync(id, default); await entered.Task.WaitAsync(ScriptedRowStore.Guard); _lifetime.Stop(); plugin.ReleaseStop.TrySetResult();
        await restart.WaitAsync(ScriptedRowStore.Guard); plugin.Stops.Should().Be(1); manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task A_joiner_of_a_queued_start_that_finds_the_instance_running_gets_ok()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => WaitForGuard(entered, release, RefusalKind.LeaseLost));
        var manager = Manager(); var id = Guid.NewGuid(); LaneHarness.RegisterRunning(manager, id, new BlockingPlugin(), 1);
        var reload = manager.ReloadPluginInstanceWithResultAsync(id, default); await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        var queued = manager.StartInstanceWithResultAsync(id, default); var joiner = manager.StartInstanceWithResultAsync(id, default); release.TrySetResult();
        await reload.WaitAsync(ScriptedRowStore.Guard); (await queued.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Ok>();
        (await joiner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Ok>(); _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task An_owner_that_cancels_a_queued_start_of_a_running_instance_throws()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => WaitForGuard(entered, release, RefusalKind.LeaseLost));
        var manager = Manager(); var id = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, id, new BlockingPlugin(), 1);
        var reload = manager.ReloadPluginInstanceWithResultAsync(id, default);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        using var cts = new CancellationTokenSource();
        var start = manager.StartInstanceAsync(id, cts.Token);
        cts.Cancel();
        release.TrySetResult();
        await reload.WaitAsync(ScriptedRowStore.Guard);

        Func<Task> act = () => start;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        manager.IsInstanceRunning(id).Should().BeTrue();
        _rows.Reads.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unexpected_guard_exception_is_a_failure_even_when_it_looks_like_a_cancellation(bool hostStops)
    {
        Exception thrown = hostStops
            ? new InvalidOperationException("guard failed")
            : new OperationCanceledException("lease wait timed out");
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw thrown);
        var manager = Manager(); var id = Guid.NewGuid();
        if (hostStops) _lifetime.Stop();

        var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Abandoned.Should().BeFalse();
        exit.Failure!.SourceException.Should().BeSameAs(thrown);
        manager.GetHealthSnapshot(id).FaultedReason.Should().Be(thrown.Message);
        if (!hostStops) exit.Result.Should().BeOfType<CallResult.Failed>();
    }

    [Fact]
    public async Task Forget_cancelled_while_queued_keeps_the_record()
    {
        _rows = new ScriptedRowStore { Cooperative = false }; var manager = Manager(); var id = Guid.NewGuid(); _records.SetFinal(id, TypeId, null, InstanceStatus.Stopped);
        var start = manager.StartInstanceWithResultAsync(id, default); var read = await _rows.NextReadAsync(); using var cts = new CancellationTokenSource();
        var forget = manager.ForgetInstanceAsync(id, cts.Token); cts.Cancel(); read.Release(new PluginInstanceRow(TypeId, true, 1));
        await start.WaitAsync(ScriptedRowStore.Guard); await forget.WaitAsync(ScriptedRowStore.Guard); _records.Get(id).Should().NotBeNull();
    }

    [Fact]
    public async Task A_cancelled_stop_answers_normally_to_its_throwing_owner()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new CancelOnStopPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1); using var cts = new CancellationTokenSource();
        var stop = manager.StopInstanceAsync(id, cts.Token); await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel(); await stop.WaitAsync(ScriptedRowStore.Guard); plugin.Stops.Should().Be(1);
    }

    private static void SetFault(PluginInstanceManager manager, Guid id)
    {
        var faults = (ConcurrentDictionary<Guid, (string PluginTypeId, string ErrorMessage)>)typeof(PluginInstanceManager).GetField("faultedPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        faults[id] = (TypeId, "earlier failure");
    }

    private static async ValueTask<IAsyncDisposable> WaitCancelled(CancellationToken token, TaskCompletionSource entered)
    {
        entered.TrySetResult(); var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult()); await cancelled.Task; throw new OperationCanceledException(token);
    }

    private static async ValueTask<IAsyncDisposable> WaitForGuard(TaskCompletionSource entered, TaskCompletionSource release, RefusalKind? refusal = null)
    {
        entered.TrySetResult(); await release.Task;
        if (refusal is { } kind) throw new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException(kind);
        return new EmptyDisposable();
    }

    private sealed class EmptyDisposable : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private sealed class CancelOnStopPlugin : IReevePlugin
    {
        internal TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); internal int Stops;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Stops); StopEntered.TrySetResult(); var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult()); await cancelled.Task; throw new OperationCanceledException(cancellationToken);
        }
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class TokenPlugin : IReevePlugin
    {
        internal int Stops; internal bool Cancelled;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) { Cancelled = cancellationToken.IsCancellationRequested; Interlocked.Increment(ref Stops); return Task.CompletedTask; }
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

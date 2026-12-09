using AwesomeAssertions;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class PluginInstanceLaneTests : PluginInstanceManagerExitTestBase
{
    private ScriptedRowStore _rows = null!;
    private string? _startDatabaseName;
    private bool _auditOnly;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        if (_auditOnly)
        {
            services.AddScoped(_ => _audit);
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        if (_startDatabaseName is null)
            return Substitute.For<IServiceScopeFactory>();

        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_startDatabaseName));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory)
        => _rows ??= new ScriptedRowStore();

    private PluginInstanceManager Manager() => NewManager(new StubFactory());

    private sealed class RefusingPaths : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            new PluginAssemblyPathSelection.Refused(
                new Reeve.Application.Versioning.PluginEntry.Refused(
                    Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible,
                    RequiredSdkVersion: null,
                    Verdict: Reeve.PluginPackaging.SdkCompatibility.Judge(Reeve.Application.Versioning.LoadedSdkVersion.Current, null)),
                "1.0.0");

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }

    [Fact]
    public async Task An_operators_reload_refused_twice_with_one_reason_records_two_occurrences()
    {
        _auditOnly = true;
        AssemblyPathsOverride = new RefusingPaths();
        var manager = Manager(); var id = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, id, new BlockingPlugin(), 1);

        (await manager.ReloadPluginInstanceWithResultAsync(id, default).WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>();
        (await manager.ReloadPluginInstanceWithResultAsync(id, default).WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>();

        var occurrence = Occurrences(TypeId).Should().ContainSingle(each => each.Key.Subject is FaultSubject.Instance).Subject;
        occurrence.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_stale_check_of_a_copy_that_read_after_the_pass_leaves_its_record_alone()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        _records.SetFinal(id, TypeId, null, InstanceStatus.Running);
        IRunningPluginInstances running = manager;

        running.TryRequestStopIfStale(id, 0, out var completion).Should().BeFalse();
        (await completion.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.NotApplicable>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Running);
        plugin.Stops.Should().Be(0);
        manager.IsInstanceRunning(id).Should().BeTrue();
    }

    [Fact]
    public async Task A_stale_check_that_meets_a_newer_pending_start_queues_no_cleanup_stop()
    {
        _startDatabaseName = "lane_start_" + Guid.NewGuid().ToString("N");
        var manager = NewManager(new HealthyFactory(new BlockingPlugin()));
        _rows.Cooperative = false;
        var id = Guid.NewGuid();
        _records.SetFinal(id, TypeId, null, InstanceStatus.Running);
        IRunningPluginInstances running = manager;
        var pass = running.NextReadSequence();
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();

        running.TryRequestStopIfStale(id, pass, out var check).Should().BeFalse();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        var started = await start.WaitAsync(ScriptedRowStore.Guard);
        started.Should().BeOfType<CallResult.Ok>(started.ToString());
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);

        (await check.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.NotApplicable>();
        manager.IsInstanceRunning(id).Should().BeTrue();
        _records.Get(id)!.Status.Should().NotBe(InstanceStatus.Stopped);
    }

    private sealed class HealthyFactory(IReevePlugin plugin) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Healthy";
        public string Description => "Test factory with a healthy plugin.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => plugin;
    }

    [Fact]
    public async Task StopAll_warns_once_for_each_instance_that_failed_to_stop()
    {
        var log = new StartRefusals.RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(new StubFactory(), logger: log);
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, a, new StubPlugin { StopThrows = new InvalidOperationException("stop failed") }, 1);
        LaneHarness.RegisterRunning(manager, b, new StubPlugin { StopThrows = new InvalidOperationException("stop failed") }, 1);

        await manager.StopAllAsync(default).WaitAsync(ScriptedRowStore.Guard);

        var warnings = log.At(LogLevel.Warning).Where(line => line.Contains("failed to stop:", StringComparison.Ordinal)).ToArray();
        warnings.Should().HaveCount(2);
        warnings.Should().ContainSingle(line => line.Contains(a.ToString(), StringComparison.Ordinal));
        warnings.Should().ContainSingle(line => line.Contains(b.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reload_whose_caller_cancels_during_its_stop_half_throws()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var reload = manager.ReloadPluginInstanceAsync(id, cts.Token);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();
        plugin.ReleaseStop.TrySetResult();

        Func<Task> act = () => reload;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(0);
        manager.IsInstanceRunning(id).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_whose_caller_cancels_while_its_guard_waits_throws_and_keeps_the_instance()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => ThrowWhenCancelled(entered, call.Arg<CancellationToken>()));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var reload = manager.ReloadPluginInstanceAsync(id, cts.Token);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();

        Func<Task> act = () => reload;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(0);
        manager.IsInstanceRunning(id).Should().BeTrue();
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task A_reload_whose_caller_cancels_while_a_blind_guard_holds_it_throws_and_keeps_the_instance()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => WaitForGuard(entered, release));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var reload = manager.ReloadPluginInstanceAsync(id, cts.Token);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();
        release.TrySetResult();

        Func<Task> act = () => reload;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(0);
        manager.IsInstanceRunning(id).Should().BeTrue();
    }

    [Fact]
    public async Task A_reload_whose_stop_half_host_stopping_cuts_short_returns()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var plugin = new StubPlugin
        {
            OnStop = _ => _lifetime.Stop(),
            StopThrows = new OperationCanceledException(),
        };
        LaneHarness.RegisterRunning(manager, id, plugin, 1);

        Func<Task> act = () => manager.ReloadPluginInstanceAsync(id, default);
        await act.Should().NotThrowAsync().WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_finished_stop_is_not_cancelled_by_its_callers_later_cancel()
    {
        CancellationToken handed = default;
        var manager = Manager(); var id = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, id, new StubPlugin { OnStop = token => handed = token }, 1);
        using var cts = new CancellationTokenSource();

        (await manager.StopInstanceWithResultAsync(id, cts.Token).WaitAsync(ScriptedRowStore.Guard))
            .Should().BeOfType<CallResult.Stopped>();
        cts.Cancel();
        handed.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_finished_start_is_not_cancelled_by_the_host_stopping_later()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        _rows.Rows[id] = new(TypeId, true, 1);
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        read.Release(new(TypeId, true, 1));
        await start.WaitAsync(ScriptedRowStore.Guard);

        _lifetime.Stop();
        read.Token.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_restart_cancels_the_first_restarts_start_and_starts_on_its_own_read()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var first = manager.RestartInstanceAsync(id, default);
        var read1 = await _rows.NextReadAsync();
        var second = manager.RestartInstanceAsync(id, default);
        read1.Token.IsCancellationRequested.Should().BeTrue();
        await first.WaitAsync(ScriptedRowStore.Guard);
        var read2 = await _rows.NextReadAsync();
        read2.Token.IsCancellationRequested.Should().BeFalse();
        read2.Release(null);
        await second.WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(2);
    }

    [Fact]
    public async Task Each_later_restart_cancels_the_start_before_it_through_a_fourth_edit()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var previous = Task.CompletedTask;
        ScriptedRowStore.HeldRead? priorRead = null;
        for (var i = 1; i <= 4; i++)
        {
            var current = manager.RestartInstanceAsync(id, default);
            if (priorRead is not null)
            {
                priorRead.Token.IsCancellationRequested.Should().BeTrue();
                await previous.WaitAsync(ScriptedRowStore.Guard);
            }
            priorRead = await _rows.NextReadAsync();
            previous = current;
        }
        priorRead!.Token.IsCancellationRequested.Should().BeFalse();
        _rows.Reads.Should().Be(4);
        priorRead.Release(null);
        await previous.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task Edits_that_arrive_while_a_start_ignores_its_token_run_only_the_last_one()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var calls = new List<Task> { manager.RestartInstanceAsync(id, default) };
        var read1 = await _rows.NextReadAsync();
        calls.Add(manager.RestartInstanceAsync(id, default));
        calls.Add(manager.RestartInstanceAsync(id, default));
        calls.Add(manager.RestartInstanceAsync(id, default));
        read1.Token.IsCancellationRequested.Should().BeTrue();
        read1.Release(new PluginInstanceRow(TypeId, true, 1));
        var read2 = await _rows.NextReadAsync();
        _rows.Reads.Should().Be(2);
        read2.Release(null);
        await Task.WhenAll(calls).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_stop_requested_during_a_slow_start_cancels_it_at_once_and_completes_when_it_unwinds()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var stop = manager.StopInstanceWithResultAsync(id, default);
        read.Token.IsCancellationRequested.Should().BeTrue();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        (await stop.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Stopped>();
        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        manager.IsInstanceRunning(id).Should().BeFalse();
    }

    [Fact]
    public async Task A_restart_takes_the_running_instance_out_before_its_stop_finishes()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var restart = manager.RestartInstanceAsync(id, default);
        var firstExit = await Task.WhenAny(plugin.StopEntered.Task, restart).WaitAsync(ScriptedRowStore.Guard);
        if (firstExit == restart)
            await restart.WaitAsync(ScriptedRowStore.Guard);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        manager.IsInstanceRunning(id).Should().BeFalse();
        manager.GetPlugin(id).Should().BeNull();
        plugin.ReleaseStop.TrySetResult();
        var read = await _rows.NextReadAsync();
        read.Release(null);
        await restart.WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(1); plugin.Disposes.Should().Be(1);
    }

    [Fact]
    public async Task A_superseded_restart_still_stops_the_plugin_it_took_out()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var first = manager.RestartInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        var second = manager.RestartInstanceAsync(id, default);
        plugin.ReleaseStop.TrySetResult();
        await first.WaitAsync(ScriptedRowStore.Guard);
        var read = await _rows.NextReadAsync();
        read.Id.Should().Be(id);
        read.Release(null);
        await second.WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(1); plugin.Disposes.Should().Be(1); _rows.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_start_joins_a_restart_already_under_way()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var restart = manager.RestartInstanceAsync(id, default);
        var read = await _rows.NextReadAsync();
        var start = manager.StartInstanceWithResultAsync(id, default);
        start.IsCompleted.Should().BeFalse();
        read.Release(null);
        await Task.WhenAll(restart, start).WaitAsync(ScriptedRowStore.Guard);
        (await start).Should().BeOfType<CallResult.NotStarted>();
        _rows.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_start_of_a_running_instance_answers_at_once()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, id, new BlockingPlugin(), 1);
        (await manager.StartInstanceWithResultAsync(id, default).WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Ok>();
        _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_caller_that_cancels_its_start_cancels_that_start()
    {
        var manager = Manager(); var id = Guid.NewGuid(); using var cts = new CancellationTokenSource();
        var start = manager.StartInstanceAsync(id, cts.Token);
        var read = await _rows.NextReadAsync(); cts.Cancel();
        read.Token.IsCancellationRequested.Should().BeTrue();
        Func<Task> act = () => start;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_joining_caller_that_gives_up_leaves_the_shared_start_running()
    {
        var manager = Manager(); var id = Guid.NewGuid(); using var cts = new CancellationTokenSource();
        var first = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var joiner = manager.StartInstanceWithResultAsync(id, cts.Token);
        cts.Cancel();
        (await joiner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        read.Token.IsCancellationRequested.Should().BeFalse();
        read.Release(null); await first.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task Host_stopping_cancels_the_start_under_way_and_queued_ones_never_read()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var first = manager.RestartInstanceAsync(id, default);
        var read = await _rows.NextReadAsync();
        var second = manager.ReloadPluginInstanceWithResultAsync(id, default);
        var queuedStart = manager.StartInstanceWithResultAsync(id, default);
        _lifetime.Stop();
        read.Token.IsCancellationRequested.Should().BeTrue();
        await first.WaitAsync(ScriptedRowStore.Guard);
        (await second.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Refused>();
        (await queuedStart.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Refused>();
        _rows.Reads.Should().Be(1);
    }

    [Fact]
    public async Task StopAll_stops_running_instances_concurrently()
    {
        var manager = Manager(); var first = new BlockingPlugin(); var second = new BlockingPlugin();
        var firstId = Guid.NewGuid();
        LaneHarness.RegisterRunning(manager, firstId, first, 1);
        LaneHarness.RegisterRunning(manager, Guid.NewGuid(), second, 1);
        var stopping = manager.StopAllAsync(default);
        await Task.WhenAll(first.StopEntered.Task, second.StopEntered.Task).WaitAsync(ScriptedRowStore.Guard);
        var extraStop = manager.StopInstanceWithResultAsync(firstId, default);
        first.ReleaseStop.TrySetResult();
        await extraStop.WaitAsync(ScriptedRowStore.Guard);
        stopping.IsCompleted.Should().BeFalse();
        second.ReleaseStop.TrySetResult();
        await stopping.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_restart_whose_guard_throws_stops_the_plugin_it_took_out_reports_the_failure_and_leaves_the_lane_usable()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard failed"));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var restart = manager.RestartInstanceAsync(id, default);
        plugin.ReleaseStop.TrySetResult();
        Func<Task> act = () => restart;
        await act.Should().ThrowAsync<InvalidOperationException>().WaitAsync(ScriptedRowStore.Guard);
        plugin.Disposes.Should().Be(1);
        manager.GetHealthSnapshot(id).CurrentHealth.Should().Be(PluginHealthStatus.Faulted);
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
        Occurrences(TypeId).Should().ContainSingle();
        var later = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        read.Id.Should().Be(id);
        read.Release(null);
        await later.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_restart_detaches_at_request_time_while_a_reload_guard_is_held()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => WaitForGuard(entered, release));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var reload = manager.ReloadPluginInstanceWithResultAsync(id, default);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        var restart = manager.RestartInstanceAsync(id, default);
        manager.IsInstanceRunning(id).Should().BeFalse();
        release.TrySetResult();
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(1);
        plugin.ReleaseStop.TrySetResult();
        (await _rows.NextReadAsync()).Release(null);
        (await reload.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        await restart.WaitAsync(ScriptedRowStore.Guard);
        plugin.Disposes.Should().Be(1);
    }

    [Fact]
    public async Task StopAll_cancels_a_pending_start_even_when_no_instance_is_running()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var stopping = manager.StopAllAsync(default);
        read.Token.IsCancellationRequested.Should().BeTrue();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        await stopping.WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_restart_supersedes_every_pending_start_half_including_one_behind_a_reload()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var reload = manager.ReloadPluginInstanceWithResultAsync(id, default);
        var restart = manager.RestartInstanceAsync(id, default);
        read.Token.IsCancellationRequested.Should().BeTrue();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        (await reload.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        (await _rows.NextReadAsync()).Release(null);
        await restart.WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(2);
    }

    [Fact]
    public async Task A_caller_cancelled_guard_remains_an_operation_cancellation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => ThrowWhenCancelled(entered, call.Arg<CancellationToken>()));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var restart = manager.RestartInstanceAsync(id, cts.Token);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        Func<Task> act = () => restart;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
    }

    private static async ValueTask<IAsyncDisposable> ThrowWhenCancelled(
        TaskCompletionSource entered, CancellationToken token)
    {
        entered.TrySetResult();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetCanceled(token));
        await cancelled.Task;
        return new GateDisposable();
    }

    private static async ValueTask<IAsyncDisposable> WaitForGuard(
        TaskCompletionSource entered, TaskCompletionSource release)
    {
        entered.TrySetResult();
        await release.Task;
        return new GateDisposable();
    }

    private sealed class GateDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LifecycleOrderPlugin(List<string> events) : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) { events.Add("stop"); return Task.CompletedTask; }
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() { events.Add("dispose"); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task An_unpublished_started_plugin_is_stopped_before_it_is_disposed()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var events = new List<string>();
        var operation = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        operation.CancelStart();
        var lane = new PluginInstanceManager.InstanceLane();
        var tryPublish = typeof(PluginInstanceManager).GetMethod("TryPublish", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(tryPublish.GetParameters()[3].ParameterType)!;
        var published = (bool)tryPublish.Invoke(manager, [id, lane, operation, entry, Array.Empty<string>(), null,
            new RunningInstanceRevision(id, 1, 1), null])!;
        published.Should().BeFalse();
        await manager.StopAndDisposeUnpublishedPluginAsync(id, new LifecycleOrderPlugin(events), default);
        events.Should().Equal("stop", "dispose");
    }

    private sealed class TokenRecordingPlugin : IReevePlugin
    {
        internal int Stops;
        internal bool StopTokenWasCancelled;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopTokenWasCancelled = cancellationToken.IsCancellationRequested;
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_stop_during_shutdown_gets_a_live_token()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new TokenRecordingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        _lifetime.Stop();
        using var budget = new CancellationTokenSource();
        await manager.StopAllAsync(budget.Token).WaitAsync(ScriptedRowStore.Guard);
        plugin.Stops.Should().Be(1);
        plugin.StopTokenWasCancelled.Should().BeFalse();
    }

    [Fact]
    public async Task A_start_its_caller_cancels_while_queued_throws()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var stop = manager.StopInstanceWithResultAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        using var cts = new CancellationTokenSource();
        var start = manager.StartInstanceAsync(id, cts.Token);
        cts.Cancel();
        plugin.ReleaseStop.TrySetResult();
        await stop.WaitAsync(ScriptedRowStore.Guard);
        Func<Task> act = () => start;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_reload_its_caller_cancels_while_queued_throws()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var stop = manager.StopInstanceWithResultAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        using var cts = new CancellationTokenSource();
        var reload = manager.ReloadPluginInstanceAsync(id, cts.Token);
        cts.Cancel();
        plugin.ReleaseStop.TrySetResult();
        await stop.WaitAsync(ScriptedRowStore.Guard);
        Func<Task> act = () => reload;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_restart_guard_refusal_stops_its_detached_entry_and_returns_refused()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException(RefusalKind.Stopping));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new TokenRecordingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var exit = await manager.RequestRestart(id).WaitAsync(ScriptedRowStore.Guard);
        exit.Result.Should().BeOfType<CallResult.Refused>();
        exit.Failure!.SourceException.Should().BeOfType<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException>();
        plugin.Stops.Should().Be(1);
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task Forget_does_not_remove_a_record_when_its_caller_cancels_while_queued()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        _records.SetFinal(id, TypeId, null, InstanceStatus.Stopped);
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        using var cts = new CancellationTokenSource();
        var forget = manager.ForgetInstanceAsync(id, cts.Token);
        cts.Cancel();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        await start.WaitAsync(ScriptedRowStore.Guard);
        await forget.WaitAsync(ScriptedRowStore.Guard);
        _records.Get(id).Should().NotBeNull();
    }

    [Fact]
    public async Task A_start_does_not_join_a_start_its_own_caller_cancelled()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        using var owner = new CancellationTokenSource();
        var first = manager.StartInstanceWithResultAsync(id, owner.Token);
        var read1 = await _rows.NextReadAsync();
        owner.Cancel();
        var second = manager.StartInstanceAsync(id, default);
        read1.Release(new PluginInstanceRow(TypeId, true, 1));
        await first.WaitAsync(ScriptedRowStore.Guard);
        var read2 = _rows.NextReadAsync();
        var winner = await Task.WhenAny(second, read2).WaitAsync(ScriptedRowStore.Guard);
        ReferenceEquals(winner, read2).Should().BeTrue();
        (await read2).Release(null);
        await second.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_cancel_after_a_non_cooperative_read_keeps_the_standing_fault()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        _records.SetFinal(id, TypeId, null, InstanceStatus.Faulted);
        var faults = (ConcurrentDictionary<Guid, (string PluginTypeId, string ErrorMessage)>)typeof(PluginInstanceManager)
            .GetField("faultedPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        faults[id] = (TypeId, "earlier failure");
        using var cts = new CancellationTokenSource();
        var start = manager.StartInstanceWithResultAsync(id, cts.Token);
        var read = await _rows.NextReadAsync();
        cts.Cancel();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        await start.WaitAsync(ScriptedRowStore.Guard);
        manager.GetHealthSnapshot(id).FaultedReason.Should().Be("earlier failure");
    }

    [Fact]
    public async Task A_stale_check_of_an_instance_this_replica_does_not_run_answers_not_applicable()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var faults = (ConcurrentDictionary<Guid, (string PluginTypeId, string ErrorMessage)>)typeof(PluginInstanceManager)
            .GetField("faultedPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        faults[id] = (TypeId, "earlier failure");
        IRunningPluginInstances running = manager;
        running.TryRequestStopIfStale(id, running.NextReadSequence(), out var completion).Should().BeFalse();
        (await completion.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.NotApplicable>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task A_duplicate_grant_reload_is_not_scheduled_again()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var stop = manager.StopInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        var grant = PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty);

        manager.RequestReloadForGrant(id, grant).Scheduled.Should().BeTrue();
        manager.RequestReloadForGrant(id, grant).Scheduled.Should().BeFalse();

        plugin.ReleaseStop.TrySetResult();
        await stop.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_duplicate_pool_reload_for_the_same_pool_is_not_scheduled_again_and_one_for_another_pool_is()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var stop = manager.StopInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);

        var first = manager.RequestReloadForPool(id, "second");
        var duplicate = manager.RequestReloadForPool(id, "second");
        first.Scheduled.Should().BeTrue();
        duplicate.Scheduled.Should().BeFalse();
        duplicate.Completion.Should().BeSameAs(first.Completion, "a duplicate waits for the outcome of the pending reload");
        manager.RequestReloadForPool(id, "third").Scheduled.Should().BeTrue();

        plugin.ReleaseStop.TrySetResult();
        await stop.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_pool_reload_for_an_instance_that_is_not_running_and_has_no_pending_work_is_not_scheduled()
    {
        var manager = Manager(); var id = Guid.NewGuid();

        var (scheduled, completion) = manager.RequestReloadForPool(id, "second");

        scheduled.Should().BeFalse();
        (await completion.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.NotApplicable>();
    }

    [Fact]
    public async Task A_pool_reload_for_a_plugin_that_runs_in_its_assigned_pool_answers_not_applicable_and_leaves_it_running()
    {
        await using var rig = await PooledRig.StartAsync();
        await rig.AddPoolAsync("second");
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(default).WaitAsync(ScriptedRowStore.Guard);
        var manager = Manager();
        LaneHarness.RegisterRunning(manager, instance.InstanceId, instance.Plugin, 1);

        var (scheduled, completion) = manager.RequestReloadForPool(instance.InstanceId, "second");

        scheduled.Should().BeTrue("the instance is running");
        (await completion.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.NotApplicable>("its type is assigned to the pool it runs in");
        manager.IsInstanceRunning(instance.InstanceId).Should().BeTrue();
        rig.Calls.CountOf(Reeve.PluginHost.Protocol.Plugins.LifecycleTargets.Stop).Should().Be(0);
    }

    [Fact]
    public async Task A_stop_supersedes_a_pending_pool_reload()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var firstStop = manager.StopInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        var (scheduled, reload) = manager.RequestReloadForPool(id, "second");
        scheduled.Should().BeTrue();

        var secondStop = manager.StopInstanceAsync(id, default);
        plugin.ReleaseStop.TrySetResult();
        await Task.WhenAll(firstStop, secondStop).WaitAsync(ScriptedRowStore.Guard);

        (await reload.WaitAsync(ScriptedRowStore.Guard)).Result.Should().BeOfType<CallResult.Cancelled>("the stop superseded it before it ran");
        manager.IsInstanceRunning(id).Should().BeFalse();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_caller_cancelled_guard_records_no_fault_or_occurrence()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => ThrowWhenCancelled(entered, call.Arg<CancellationToken>()));
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var restart = manager.RestartInstanceAsync(id, cts.Token);
        await entered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        Func<Task> act = () => restart;
        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(ScriptedRowStore.Guard);
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();
        Occurrences(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_cut_short_by_host_stopping_returns_without_reading_a_row()
    {
        var manager = Manager(); var id = Guid.NewGuid(); var plugin = new HostCancelablePlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        using var cts = new CancellationTokenSource();
        var reload = manager.ReloadPluginInstanceWithResultAsync(id, cts.Token);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        cts.Cancel();
        (await reload.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Cancelled>();
        _rows.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_joiner_while_host_stopping_receives_the_stopping_refusal()
    {
        _rows = new ScriptedRowStore { Cooperative = false };
        var manager = Manager(); var id = Guid.NewGuid();
        var owner = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        var joiner = manager.StartInstanceWithResultAsync(id, default);
        _lifetime.Stop();
        read.Release(new PluginInstanceRow(TypeId, true, 1));
        (await owner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Refused>();
        (await joiner.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Refused>();
        _rows.Reads.Should().Be(1);
    }

    private sealed class HostCancelablePlugin : IReevePlugin
    {
        internal TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            StopEntered.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
            throw new OperationCanceledException(cancellationToken);
        }
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

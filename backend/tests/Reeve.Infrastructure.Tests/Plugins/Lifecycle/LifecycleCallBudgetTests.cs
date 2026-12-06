using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class LifecycleCallBudgetTests : PluginInstanceManagerExitTestBase
{
    private readonly ScriptedRowStore _rows = new() { Cooperative = false };
    private readonly BudgetClock _clock = new(new FakeTimeProvider());

    public LifecycleCallBudgetTests() => ManagerTimeProvider = _clock;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("budget_" + Guid.NewGuid().ToString("N")));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    [Fact]
    public async Task A_stop_that_never_returns_is_cancelled_and_ends_as_failed_to_stop_once_its_budget_passes_and_frees_the_lane()
    {
        var manager = NewManager(new HangingStartFactory(new HangingStartPlugin()));
        var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);

        var stop = manager.StopInstanceWithResultAsync(id, CancellationToken.None);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);
        stop.IsCompleted.Should().BeFalse("the stop is inside its budget");
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);

        (await stop.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.FailedToStop>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        plugin.StopToken.IsCancellationRequested.Should().BeTrue();
        plugin.Disposes.Should().Be(0, "the plugin is disposed only once its abandoned stop returns");
        manager.IsInstanceRunning(id).Should().BeFalse();

        plugin.ReleaseStop.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.Disposes.Should().Be(1);
        (await manager.StopInstanceWithResultAsync(id, CancellationToken.None).WaitAsync(ScriptedRowStore.Guard))
            .Should().BeOfType<CallResult.Stopped>();
        plugin.Stops.Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_never_returns_is_cancelled_faults_the_instance_and_its_late_return_does_not_publish_it()
    {
        var plugin = new HangingStartPlugin();
        var manager = NewManager(new HangingStartFactory(plugin));
        var id = Guid.NewGuid();
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);

        var start = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await plugin.Entered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);

        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>()
            .Which.Reason.Should().Contain("StartAsync");
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
        plugin.Token.IsCancellationRequested.Should().BeTrue();
        plugin.Disposes.Should().Be(0, "the plugin is disposed only once its abandoned start returns");

        plugin.Release.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
        manager.IsInstanceRunning(id).Should().BeFalse();
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);
        plugin.Disposes.Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_blocks_its_thread_before_returning_a_task_is_bounded_like_any_other()
    {
        using var gate = new ManualResetEventSlim();
        var plugin = new HangingStartPlugin { BlockingGate = gate };
        var manager = NewManager(new HangingStartFactory(plugin));
        var id = Guid.NewGuid();
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);

        var start = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await plugin.Entered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);

        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        (await manager.StopInstanceWithResultAsync(id, CancellationToken.None).WaitAsync(ScriptedRowStore.Guard))
            .Should().BeOfType<CallResult.Stopped>();

        gate.Set();
        plugin.Release.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task While_an_abandoned_start_has_not_returned_recovery_skips_the_instance_and_an_explicit_start_is_refused()
    {
        var plugin = new HangingStartPlugin();
        var manager = NewManager(new HangingStartFactory(plugin));
        var id = Guid.NewGuid();
        await OverrunStartAsync(manager, id, plugin);

        manager.SelectInstancesNeedingRecovery([(id, TypeId)]).Should().BeEmpty();
        manager.GetHealth(id).Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.Faulted && report.Message == PluginInstanceManager.PreviousCopyStillRunning);
        var refused = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        (await refused.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>()
            .Which.Reason.Should().Be(PluginInstanceManager.PreviousCopyStillRunning);
        plugin.Starts.Should().Be(1, "no second copy is started beside the hung one");
        _records.Get(id)!.Status.Should().Be(InstanceStatus.Faulted);

        plugin.Release.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
        SpinWait.SpinUntil(() => manager.GetHealth(id).Message != PluginInstanceManager.PreviousCopyStillRunning, ScriptedRowStore.Guard)
            .Should().BeTrue();
        plugin.Stops.Should().Be(1, "a start that succeeds after it was abandoned is stopped before it is disposed");
        var again = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        (await again.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Ok>();
        plugin.Starts.Should().Be(2);
    }

    [Fact]
    public async Task Recovery_picks_the_instance_up_again_once_its_abandoned_start_and_dispose_have_returned()
    {
        var plugin = new HangingStartPlugin();
        var manager = NewManager(new HangingStartFactory(plugin));
        var id = Guid.NewGuid();
        await OverrunStartAsync(manager, id, plugin);
        manager.SelectInstancesNeedingRecovery([(id, TypeId)]).Should().BeEmpty();

        plugin.Release.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);

        SpinWait.SpinUntil(() => manager.SelectInstancesNeedingRecovery([(id, TypeId)]).Count == 1, ScriptedRowStore.Guard)
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_restart_whose_stop_never_returns_does_not_start_a_second_copy()
    {
        var fresh = new HangingStartPlugin();
        var manager = NewManager(new HangingStartFactory(fresh));
        var id = Guid.NewGuid();
        var running = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, running, 1);
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);

        var restart = manager.RestartInstanceAsync(id, CancellationToken.None);
        await running.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await restart.WaitAsync(ScriptedRowStore.Guard);

        fresh.Starts.Should().Be(0);
        manager.IsInstanceRunning(id).Should().BeFalse();
        manager.GetHealth(id).Message.Should().Be(PluginInstanceManager.PreviousCopyStillRunning);
        running.ReleaseStop.TrySetResult();
        await running.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_overrun_start_that_was_superseded_or_overtaken_by_host_stop_ends_as_cancelled_not_faulted(bool hostStopping)
    {
        var plugin = new HangingStartPlugin();
        var manager = NewManager(new HangingStartFactory(plugin));
        var id = Guid.NewGuid();
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);
        var start = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await plugin.Entered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);

        var stop = hostStopping ? null : manager.StopInstanceWithResultAsync(id, CancellationToken.None);
        if (hostStopping)
            _lifetime.Stop();
        plugin.Token.IsCancellationRequested.Should().BeTrue();
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);

        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeAssignableTo<CallResult>()
            .Which.Should().Match<CallResult>(result => result is CallResult.Cancelled || result is CallResult.Refused);
        if (stop is not null)
            (await stop.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Stopped>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        _records.Get(id)?.Status.Should().NotBe(InstanceStatus.Faulted);
        manager.GetHealthSnapshot(id).FaultedReason.Should().BeNull();

        plugin.Release.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(ScriptedRowStore.Guard);
    }

    private async Task OverrunStartAsync(PluginInstanceManager manager, Guid id, HangingStartPlugin plugin)
    {
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);
        var start = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        (await _rows.NextReadAsync()).Release(new PluginInstanceRow(TypeId, true, 1));
        await plugin.Entered.Task.WaitAsync(ScriptedRowStore.Guard);
        await budgetArmed.WaitAsync(ScriptedRowStore.Guard);
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);
        (await start.WaitAsync(ScriptedRowStore.Guard)).Should().BeOfType<CallResult.Failed>();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    private sealed class HangingStartFactory(IReevePlugin plugin) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Hanging";
        public string Description => "A plugin whose start may never return.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => plugin;
    }

    private sealed class HangingStartPlugin : IReevePlugin
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim? BlockingGate { get; init; }
        internal CancellationToken Token { get; private set; }
        internal int Disposes;
        internal int Starts;
        internal int Stops;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Starts);
            Token = cancellationToken;
            Entered.TrySetResult();
            BlockingGate?.Wait(TestContext.Current.CancellationToken);
            return Release.Task;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposes);
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BudgetClock(FakeTimeProvider inner) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<(TimeSpan Due, TaskCompletionSource Armed)> _waiters = [];

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;

        public void Advance(TimeSpan amount) => inner.Advance(amount);

        public Task NextTimer(TimeSpan due)
        {
            var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
                _waiters.Add((due, armed));
            return armed.Task;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            lock (_gate)
            {
                foreach (var waiter in _waiters.Where(waiter => waiter.Due == dueTime).ToArray())
                {
                    _waiters.Remove(waiter);
                    waiter.Armed.TrySetResult();
                }
            }
            return timer;
        }
    }
}

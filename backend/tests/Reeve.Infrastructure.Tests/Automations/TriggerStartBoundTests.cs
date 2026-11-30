using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerStartBoundTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_start_timeout_uses_the_injected_clock_and_releases_the_sync_lock()
    {
        await using var h = await Harness.CreateAsync(1);
        var first = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await first.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        var failure = h.Runner.ArmFailures[h.TriggerIds[0]];
        failure.Reason.Should().Be(TriggerArmFailureReason.TimedOut);
        failure.FailedAtUtc.Should().Be(h.Clock.GetUtcNow());
        failure.Message.Should().BeNull();
        var next = h.Runner.RunCycleAsync(CancellationToken.None);
        next.IsCompleted.Should().BeTrue();
        await next.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task A_hung_first_trigger_does_not_block_the_second_or_later_start_bounds()
    {
        await using var h = await Harness.CreateAsync(2);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await h.Plugin(0).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Plugin(1).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Plugin(1).Finish();
        await cycle.WaitAsync(WaitBound);
        h.Plugin(0).StartCalls.Should().Be(1);
        h.Plugin(1).StopCalls.Should().Be(0);
        await h.AddTriggerAsync();
        var later = h.Runner.RunCycleAsync(CancellationToken.None);
        await h.Plugin(2).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await later.WaitAsync(WaitBound);
        await h.RemoveTriggerAsync(1);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.Plugin(1).StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_hung_start_on_the_second_trigger_is_bounded_in_the_same_cycle()
    {
        await using var h = await Harness.CreateAsync(2);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await h.Plugin(0).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Plugin(1).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        h.Runner.ArmFailures.Should().ContainKeys(h.TriggerIds[0], h.TriggerIds[1]);
    }

    [Fact]
    public async Task A_successfully_armed_plugin_keeps_the_lane_token_after_five_seconds()
    {
        await using var h = await Harness.CreateAsync(1);
        using var lane = new CancellationTokenSource();
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(lane.Token);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        p.Finish();
        await cycle.WaitAsync(WaitBound);
        p.Token.IsCancellationRequested.Should().BeFalse();
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        p.Token.IsCancellationRequested.Should().BeFalse();
        lane.Cancel();
        p.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task An_abandoned_start_has_its_own_token_cancelled_at_the_bound()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        p.Token.IsCancellationRequested.Should().BeFalse();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        await p.TokenCancelled.Task.WaitAsync(WaitBound);
        p.Finish();
        await p.Disposed.Task.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task A_late_success_is_stopped_and_disposed_without_becoming_armed()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        p.Finish();
        await p.Disposed.Task.WaitAsync(WaitBound);
        p.StopCalls.Should().Be(1);
        p.DisposeCalls.Should().Be(1);
        await h.RemoveTriggerAsync(0);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        p.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_late_start_is_cleaned_up_while_the_sync_cycle_is_still_running()
    {
        await using var h = await Harness.CreateAsync(2);
        var late = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await late.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Plugin(1).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        cycle.IsCompleted.Should().BeFalse();
        late.Finish();
        await late.Disposed.Task.WaitAsync(WaitBound);
        late.StopCalls.Should().Be(1);
        cycle.IsCompleted.Should().BeFalse();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        h.Plugin(1).Finish();
    }

    [Fact]
    public async Task A_stop_that_never_returns_is_cancelled_at_its_bound_and_disposed_once_it_returns()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var arming = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        p.Finish();
        await arming.WaitAsync(WaitBound);
        p.StopCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await h.RemoveTriggerAsync(0);

        var removal = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.StopEntered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(Reeve.Infrastructure.Plugins.PluginLifecycleCall.Budget);
        await removal.WaitAsync(WaitBound);

        p.StopToken.IsCancellationRequested.Should().BeTrue();
        p.DisposeCalls.Should().Be(0);
        p.StopCompletion.TrySetResult();
        await p.Disposed.Task.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task A_late_fault_is_disposed_without_being_stopped()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        p.Fail(new InvalidOperationException("late failure"));
        await p.Disposed.Task.WaitAsync(WaitBound);
        p.StopCalls.Should().Be(0);
        p.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_pending_late_start_is_not_retried_until_disposal_then_a_fresh_instance_arms()
    {
        await using var h = await Harness.CreateAsync(1);
        var late = h.Plugin(0);
        var first = h.Runner.RunCycleAsync(CancellationToken.None);
        await late.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await first.WaitAsync(WaitBound);
        var again = h.Runner.RunCycleAsync(CancellationToken.None);
        await again.WaitAsync(WaitBound);
        late.StartCalls.Should().Be(1);
        h.FactoryCreateCalls.Should().Be(1);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.PendingStartCleared += id =>
        {
            if (id == h.TriggerIds[0]) cleared.TrySetResult();
        };
        late.Finish();
        await late.Disposed.Task.WaitAsync(WaitBound);
        late.DisposedWhileStarting.Should().BeFalse();
        await cleared.Task.WaitAsync(WaitBound);
        var nextPlugin = h.AddPlugin();
        var next = h.Runner.RunCycleAsync(CancellationToken.None);
        await nextPlugin.Entered.Task.WaitAsync(WaitBound);
        nextPlugin.Finish();
        await next.WaitAsync(WaitBound);
        await h.RemoveTriggerAsync(0);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        nextPlugin.StopCalls.Should().Be(1);
        late.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_faulted_start_records_its_message_and_disposes_the_plugin()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        p.Fail(new InvalidOperationException("start failed"));
        await cycle.WaitAsync(WaitBound);
        h.Runner.ArmFailures[h.TriggerIds[0]].Should().BeEquivalentTo(new TriggerArmFailure(
            TriggerArmFailureReason.Faulted, "start failed", h.Clock.GetUtcNow()));
        await p.Disposed.Task.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task A_successful_arm_clears_a_recorded_arm_failure()
    {
        await using var h = await Harness.CreateAsync(1);
        var bad = h.Plugin(0);
        var first = h.Runner.RunCycleAsync(CancellationToken.None);
        await bad.Entered.Task.WaitAsync(WaitBound);
        bad.Fail(new InvalidOperationException("broken"));
        await first.WaitAsync(WaitBound);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.Faulted);
        var good = h.AddPlugin();
        var second = h.Runner.RunCycleAsync(CancellationToken.None);
        await good.Entered.Task.WaitAsync(WaitBound);
        good.Finish();
        await second.WaitAsync(WaitBound);
        h.Runner.ArmFailures.Should().NotContainKey(h.TriggerIds[0]);
    }

    [Fact]
    public async Task Removing_a_failed_trigger_clears_its_arm_failure_without_a_successful_arm()
    {
        await using var h = await Harness.CreateAsync(2);
        var failed = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await failed.Entered.Task.WaitAsync(WaitBound);
        failed.Fail(new InvalidOperationException("broken"));
        var secondFailed = h.Plugin(1);
        await secondFailed.Entered.Task.WaitAsync(WaitBound);
        secondFailed.Fail(new InvalidOperationException("also broken"));
        await cycle.WaitAsync(WaitBound);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.Faulted);
        h.Runner.ArmFailures[h.TriggerIds[1]].Reason.Should().Be(TriggerArmFailureReason.Faulted);
        await h.RemoveTriggerAsync(0);
        await h.RemoveTriggerAsync(1);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.Runner.ArmFailures.Should().NotContainKey(h.TriggerIds[0]).And.NotContainKey(h.TriggerIds[1]);
    }

    [Fact]
    public async Task A_plugin_is_not_disposed_while_its_start_is_running()
    {
        await using var h = await Harness.CreateAsync(1);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        p.DisposeCalls.Should().Be(0);
        p.Finish();
        await p.Disposed.Task.WaitAsync(WaitBound);
        p.DisposeCalls.Should().Be(1);
        p.DisposedWhileStarting.Should().BeFalse();
    }

    [Fact]
    public async Task A_synchronously_blocking_start_times_out_and_releases_the_sync_lock()
    {
        await using var h = await Harness.CreateAsync(1);
        using var releaseStart = new ManualResetEventSlim(false);
        var p = h.Plugin(0);
        p.SynchronousStartGate = releaseStart;
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        var next = h.Runner.RunCycleAsync(CancellationToken.None);
        await next.WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(1);
        releaseStart.Set();
        p.Finish();
        await p.Disposed.Task.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task A_late_abandoned_instance_cannot_fire()
    {
        await using var h = await Harness.CreateAsync(1);
        await h.StartDispatcherAsync();
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        await p.Context!.FireAsync(null, null, CancellationToken.None);
        await h.Dispatcher.RunsFinishedAsync();
        h.Engine.ReceivedCalls().Should().BeEmpty();
        p.Finish();
        await p.Disposed.Task.WaitAsync(WaitBound);
    }

    [Fact]
    public async Task Cancelling_the_lane_during_a_start_rethrows_without_recording_and_disposes_late()
    {
        await using var h = await Harness.CreateAsync(1);
        await h.StartDispatcherAsync();
        using var lane = new CancellationTokenSource();
        var p = h.Plugin(0);
        p.StopCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cycle = h.Runner.RunCycleAsync(lane.Token);
        await p.Entered.Task.WaitAsync(WaitBound);
        lane.Cancel();
        await FluentActions.Awaiting(() => cycle.WaitAsync(WaitBound))
            .Should().ThrowAsync<OperationCanceledException>();
        h.Runner.ArmFailures.Should().NotContainKey(h.TriggerIds[0]);
        await p.Context!.FireAsync(null, null, CancellationToken.None);
        h.Engine.ReceivedCalls().Should().BeEmpty();
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(1);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.PendingStartCleared += id =>
        {
            if (id == h.TriggerIds[0]) cleared.TrySetResult();
        };
        p.Finish();
        await p.StopEntered.Task.WaitAsync(WaitBound);
        try
        {
            await p.Context!.FireAsync(null, null, CancellationToken.None);
            await h.Dispatcher.RunsFinishedAsync();
            h.Engine.ReceivedCalls().Should().BeEmpty();
        }
        finally
        {
            p.StopCompletion.TrySetResult();
        }
        await p.Disposed.Task.WaitAsync(WaitBound);
        await cleared.Task.WaitAsync(WaitBound);
        p.DisposedWhileStarting.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_trigger_while_its_start_is_pending_clears_failure_but_keeps_the_skip_until_cleanup()
    {
        await using var h = await Harness.CreateAsync(1);
        var old = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await old.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.TimedOut);
        await h.RemoveTriggerAsync(0);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.Runner.ArmFailures.Should().NotContainKey(h.TriggerIds[0]);
        await h.ReAddTriggerAsync(0, "{\"new\":\"configuration\"}");
        var beforeLateCompletion = h.Runner.RunCycleAsync(CancellationToken.None);
        await beforeLateCompletion.WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(1);

        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.PendingStartCleared += id =>
        {
            if (id == h.TriggerIds[0]) cleared.TrySetResult();
        };
        old.Finish();
        await old.Disposed.Task.WaitAsync(WaitBound);
        await cleared.Task.WaitAsync(WaitBound);
        var fresh = h.AddPlugin();
        var afterCleanup = h.Runner.RunCycleAsync(CancellationToken.None);
        await fresh.Entered.Task.WaitAsync(WaitBound);
        fresh.Finish();
        await afterCleanup.WaitAsync(WaitBound);
        await h.RemoveTriggerAsync(0);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        fresh.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_feed_lane_preserves_a_leader_pending_start_and_deassign_clears_its_failure()
    {
        await using var h = await Harness.CreateAsync(2);
        var p = h.Plugin(0);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await p.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Plugin(1).Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.TimedOut);
        h.Runner.ArmFailures[h.TriggerIds[1]].Reason.Should().Be(TriggerArmFailureReason.TimedOut);
        await h.Runner.RunCycleAsync(CancellationToken.None, includeLeaderOwned: false).WaitAsync(WaitBound);
        h.Runner.ArmFailures.Should().ContainKeys(h.TriggerIds[0], h.TriggerIds[1]);
        h.FactoryCreateCalls.Should().Be(2);
        await h.Runner.StopLeaderOwnedTriggersAsync();
        h.Runner.ArmFailures.Should().NotContainKey(h.TriggerIds[0]).And.NotContainKey(h.TriggerIds[1]);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(2);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearedCount = 0;
        h.Runner.PendingStartCleared += id =>
        {
            if (h.TriggerIds.Take(2).Contains(id))
            {
                if (Interlocked.Increment(ref clearedCount) == 2) cleared.TrySetResult();
            }
        };
        p.Finish();
        h.Plugin(1).Finish();
        await cleared.Task.WaitAsync(WaitBound);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;
        private readonly List<ParkedPlugin> _plugins = [];
        private readonly Factory _factory;
        private readonly IServiceScopeFactory _scopes;
        private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
        private bool _dispatcherStarted;
        public TriggerSyncRunner Runner { get; }
        public IWorkflowEngine Engine => _engine;
        public TriggerRunDispatcher Dispatcher { get; } = TestTriggerRunDispatcher.Unstarted();
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.Parse("2026-10-23T00:00:00Z"));
        public TimerSignalingTimeProvider TimeProvider { get; }
        public List<Guid> TriggerIds { get; }
        public Guid AutomationId { get; }
        public int FactoryCreateCalls { get; private set; }

        private Harness(ReeveDbContext db, List<Guid> triggerIds, Guid automationId)
        {
            _db = db;
            TriggerIds = triggerIds;
            AutomationId = automationId;
            TimeProvider = new TimerSignalingTimeProvider(Clock);
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            _scopes = Substitute.For<IServiceScopeFactory>();
            _scopes.CreateScope().Returns(scope);
            _factory = new Factory(this);
            Runner = new TriggerSyncRunner(_scopes, new TriggerPluginRegistry([_factory], []),
                _engine, TestTriggerSync.Reloader(), new SafeModeState(false, null),
                NullLogger<TriggerSyncRunner>.Instance, Dispatcher, TestWakeSource.Over(),
                TestTriggerSync.Gate(_scopes), TestTriggerSync.PermissiveFireDedup(),
                Options.Create(new WorkflowOptions()), TimeProvider, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopes), TestTriggerSync.Serving());
        }

        public Task WaitForStartTimerAsync() => TimeProvider.WaitForTimerAsync(WaitBound);

        public static async Task<Harness> CreateAsync(int count)
        {
            var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var owner = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var automation = new Automation(Guid.NewGuid(), "automation", null, Guid.NewGuid(), null,
                true, false, owner, now);
            db.Automations.Add(automation);
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
            foreach (var id in ids)
                db.AutomationTriggers.Add(new AutomationTrigger(id, automation.Id, "Parked", "{}", true, now));
            await db.SaveChangesAsync();
            var harness = new Harness(db, ids, automation.Id);
            foreach (var _ in ids) harness.AddPlugin();
            return harness;
        }

        public ParkedPlugin Plugin(int index) => _plugins[index];
        public ParkedPlugin AddPlugin()
        {
            var plugin = new ParkedPlugin();
            _plugins.Add(plugin);
            return plugin;
        }

        public async Task RemoveTriggerAsync(int index)
        {
            _db.AutomationTriggers.Remove(await _db.AutomationTriggers.FindAsync(TriggerIds[index])
                ?? throw new InvalidOperationException("trigger missing"));
            await _db.SaveChangesAsync();
        }

        public async Task AddTriggerAsync()
        {
            var id = Guid.NewGuid();
            _db.AutomationTriggers.Add(new AutomationTrigger(id, AutomationId, "Parked", "{}", true,
                DateTimeOffset.UtcNow));
            TriggerIds.Add(id);
            await _db.SaveChangesAsync();
            AddPlugin();
        }

        public async Task ReAddTriggerAsync(int index, string configurationJson)
        {
            _db.AutomationTriggers.Add(new AutomationTrigger(TriggerIds[index], AutomationId, "Parked",
                configurationJson, true, DateTimeOffset.UtcNow));
            await _db.SaveChangesAsync();
        }

        public async Task StartDispatcherAsync()
        {
            await Dispatcher.StartAsync(CancellationToken.None);
            _dispatcherStarted = true;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var plugin in _plugins)
            {
                plugin.SynchronousStartGate?.Set();
                plugin.Finish();
            }
            await Runner.StopLeaderOwnedTriggersAsync();
            await Runner.StopFeedDrivenTriggersAsync();
            foreach (var plugin in _plugins.Where(plugin => plugin.WasCreated))
                await plugin.Disposed.Task.WaitAsync(WaitBound);
            if (_dispatcherStarted)
                await Dispatcher.StopAndDisposeAsync();
            else
                Dispatcher.Dispose();
            await _db.DisposeAsync();
        }

        private sealed class Factory(Harness harness) : ITriggerPluginFactory
        {
            public string TriggerTypeId => "Parked";
            public string DisplayName => TriggerTypeId;
            public string Description => TriggerTypeId;
            public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
            public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
            {
                harness.FactoryCreateCalls++;
                return (harness._plugins.FirstOrDefault(plugin => !plugin.WasCreated) ?? harness.AddPlugin())
                    .MarkCreated();
            }
        }
    }

    private sealed class TimerSignalingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly SemaphoreSlim _created = new(0);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            _created.Release();
            return timer;
        }

        public Task WaitForTimerAsync(TimeSpan timeout) => _created.WaitAsync(timeout);
    }

    private sealed class ParkedPlugin : ITriggerPlugin
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TokenCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? StopCompletion { get; set; }
        public bool WasCreated { get; private set; }
        public bool DisposedWhileStarting { get; private set; }
        public ManualResetEventSlim? SynchronousStartGate { get; set; }
        public TriggerContext? Context { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public CancellationToken Token { get; private set; }
        public ITriggerPlugin MarkCreated() { WasCreated = true; return this; }
        public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            StartCalls++;
            Token = cancellationToken;
            cancellationToken.Register(() => TokenCancelled.TrySetResult());
            Context = context;
            Entered.TrySetResult();
            SynchronousStartGate?.Wait();
            await _completion.Task;
        }
        public void Finish() => _completion.TrySetResult();
        public void Fail(Exception exception) => _completion.TrySetException(exception);
        public CancellationToken StopToken { get; private set; }
        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopToken = cancellationToken;
            StopCalls++;
            StopEntered.TrySetResult();
            return StopCompletion?.Task ?? Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            DisposedWhileStarting = !_completion.Task.IsCompleted;
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

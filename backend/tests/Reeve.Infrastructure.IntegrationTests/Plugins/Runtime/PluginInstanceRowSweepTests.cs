using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceRowSweepTests : PluginInstanceManagerExitTestBase
{
    private RowStore store = null!;
    private readonly List<CountingPlugin> created = [];
    private volatile bool failStarts;
    private volatile TaskCompletionSource? startGate;
    private volatile TaskCompletionSource? stopGate;

    private PluginInstanceManager Manager(bool bootFinished = true)
    {
        var manager = NewManager(new CountingFactory(() => failStarts, created, () => startGate, () => stopGate));
        if (bootFinished)
        {
            _records.MarkBootFinished();
        }

        return manager;
    }

    private PassDriver Reconciler(PluginInstanceManager manager) => new(manager, store);

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) =>
        store = new RowStore(scopeFactory);

    private static IRunningPluginInstances Running(PluginInstanceManager manager) => manager;

    private int Starts => created.Sum(plugin => plugin.Starts);

    private void Advance(Guid? id = null)
    {
        var target = id ?? _instanceId;
        var row = _db.PluginInstances.Single(p => p.Id == target);
        _db.Entry(row).Property(nameof(PluginInstance.ConfigRevision)).CurrentValue = row.ConfigRevision + 1;
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void Disable(Guid? id = null)
    {
        var target = id ?? _instanceId;
        _db.PluginInstances.Single(p => p.Id == target).SetEnabled(false, DateTimeOffset.UtcNow);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void Enable(Guid? id = null)
    {
        var target = id ?? _instanceId;
        _db.PluginInstances.Single(p => p.Id == target).SetEnabled(true, DateTimeOffset.UtcNow);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void Delete(Guid? id = null)
    {
        var target = id ?? _instanceId;
        _db.PluginInstances.Remove(_db.PluginInstances.Single(p => p.Id == target));
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task An_unchanged_row_keeps_the_running_instance()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        var running = manager.GetPlugin(_instanceId);

        for (var pass = 0; pass < 3; pass++)
        {
            (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0);
        }

        Starts.Should().Be(1, "a row that has not moved is not a reason to touch the instance");
        manager.GetPlugin(_instanceId).Should().BeSameAs(running);
    }

    [Fact]
    public async Task A_disabled_row_stops_the_instance_whose_hint_was_lost()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Disable();

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(1);
        await manager.SettledAsync(_instanceId);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public async Task A_second_pass_after_a_disable_finds_nothing_left_to_act_on()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Disable();

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(1);
        await manager.SettledAsync(_instanceId);
        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0,
            "the stopped copy left no entry to compare");

        Running(manager).RunningRevisions().Should().BeEmpty("a stopped instance is not a running one");

        Enable();
        Advance();
        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0);
        await manager.SettledAsync(_instanceId);
        Starts.Should().Be(1, "the sweep starts nothing, so a stopped copy stays stopped");
    }

    [Fact]
    public async Task A_deleted_row_stops_and_forgets_the_instance()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Delete();

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(1);
        await manager.SettledAsync(_instanceId);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        _records.Get(_instanceId).Should().BeNull("nothing may outlive an instance whose row is gone");
    }

    [Fact]
    public async Task An_operator_config_edit_restarts_once()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        var running = manager.GetPlugin(_instanceId);
        Advance();

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(1);
        await manager.SettledAsync(_instanceId);
        Starts.Should().Be(2);
        manager.GetPlugin(_instanceId).Should().NotBeSameAs(running);

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0);
        await manager.SettledAsync(_instanceId);
        Starts.Should().Be(2, "the instance now runs on the revision the row holds");
    }

    [Fact]
    public async Task A_plugin_saving_its_own_config_restarts_nothing()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        var running = manager.GetPlugin(_instanceId);

        var inner = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        await new OwnerScopedIntegrationSettingsStore(inner, TypeId, _instanceId, _db,
                new EfInstanceConfigWriteCoordinator(_db), PluginConfigHostFields.ReadBy([]))
            .SaveInstanceConfigAsync(
                _instanceId,
                new Dictionary<string, string> { ["refreshToken"] = "rotated" },
                ["refreshToken"],
                DateTimeOffset.UtcNow,
                CancellationToken.None);

        await reconciler.ReconcileAsync(null, CancellationToken.None);
        await reconciler.ReconcileAsync(null, CancellationToken.None);
        await manager.SettledAsync(_instanceId);

        Starts.Should().Be(1, "a plugin's own write is state it persists, not a configuration an operator changed");
        manager.GetPlugin(_instanceId).Should().BeSameAs(running);
    }

    [Fact]
    public async Task A_failed_restart_is_recovered_once_and_then_left_alone()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Advance();

        failStarts = true;
        await reconciler.ReconcileAsync(null, CancellationToken.None);
        await manager.SettledAsync(_instanceId);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Faulted);

        failStarts = false;
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None)).Should().Be(1);
        await manager.SettledAsync(_instanceId);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();

        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0);
        await manager.SettledAsync(_instanceId);
        Starts.Should().Be(3, "the recovery's start recorded the revision the row holds");
    }

    [Fact]
    public async Task A_stale_disable_does_not_stop_an_instance_started_since()
    {
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        var stale = Running(manager).RunningRevisions().Single().ReadSeq;

        await manager.StopInstanceAsync(_instanceId, CancellationToken.None);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        var scheduled = Running(manager).TryRequestStopIfStale(_instanceId, stale, out var completion);

        scheduled.Should().BeFalse("the copy started since, so the stop is not scheduled");
        (await completion).Result.Should().BeOfType<CallResult.NotApplicable>();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        Starts.Should().Be(2);
    }

    [Fact]
    public async Task A_reload_that_reads_a_row_disabled_meanwhile_starts_nothing()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stopGate = gate;
        var reload = manager.RestartInstanceAsync(_instanceId, CancellationToken.None);
        (await WaitUntilAsync(() => created.Count == 1 && created[0].Stopped))
            .Should().BeTrue("the reload must be inside its stop, holding the gate, before the disable lands");

        Disable();
        var outcome = await reconciler.ReconcileAsync(_instanceId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        gate.SetResult();

        await reload.WaitAsync(TimeSpan.FromSeconds(10));
        await manager.SettledAsync(_instanceId);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the row the reload read said disabled, so it started nothing");
        Starts.Should().Be(1, "no second plugin object may be built for a row that says disabled");
        Running(manager).RunningRevisions().Should().BeEmpty("nothing that did not start may be recorded as running");
        outcome.Acted.Should().Be(0, "the pending reload has not stamped yet and the copy is detached, so the pass has nothing to converge");
    }

    [Fact]
    public async Task A_restart_whose_row_is_disabled_starts_nothing()
    {
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Disable();

        await manager.RestartInstanceAsync(_instanceId, CancellationToken.None);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the row the restart read says disabled");
        Starts.Should().Be(1, "no second object is built for a row that says disabled");
        Running(manager).RunningRevisions().Should().BeEmpty("a start that did not run records no revision");
    }

    [Fact]
    public async Task A_pass_does_not_stop_a_copy_that_read_the_row_after_it()
    {
        var manager = Manager();
        var held = new HoldsAfterStamp(manager);
        var reconciler = new PassDriver(held, store);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Disable();

        var pass = reconciler.ReconcileAsync(_instanceId, CancellationToken.None);
        (await WaitUntilAsync(() => held.Stamped))
            .Should().BeTrue("the pass must have read the row and taken its stamp before the re-enable lands");

        Enable();
        await manager.StopInstanceAsync(_instanceId, CancellationToken.None);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        held.Release();

        var outcome = await pass.WaitAsync(TimeSpan.FromSeconds(10));

        outcome.Acted.Should().Be(0, "the copy read the row after this pass did");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue("an enabled row's copy is not stopped on an older read");
        Starts.Should().Be(2);
    }

    [Fact]
    public async Task A_stale_revision_does_not_restart_an_instance_on_a_newer_one()
    {
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Advance();
        Advance();
        await manager.RestartInstanceAsync(_instanceId, CancellationToken.None);
        Starts.Should().Be(2);

        var scheduled = Running(manager).TryRequestRestartIfBehind(_instanceId, 1, Running(manager).NextReadSequence(), out var completion);

        scheduled.Should().BeFalse("the instance has moved past the revision, so no restart is scheduled");
        (await completion).Result.Should().BeOfType<CallResult.NotApplicable>();
        Starts.Should().Be(2, "an instance that has moved past the revision is not restarted back onto it");
    }

    [Fact]
    public async Task A_restart_at_the_revision_the_copy_already_runs_is_not_applied()
    {
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Advance();
        await manager.RestartInstanceAsync(_instanceId, CancellationToken.None);
        Starts.Should().Be(2);
        var revision = _db.PluginInstances.Single(instance => instance.Id == _instanceId).ConfigRevision;

        var scheduled = Running(manager).TryRequestRestartIfBehind(_instanceId, revision, Running(manager).NextReadSequence(), out var completion);

        scheduled.Should().BeFalse("the copy is already on the row's revision, so no restart is scheduled");
        (await completion).Result.Should().BeOfType<CallResult.NotApplicable>();
        Starts.Should().Be(2, "a copy already on the row's revision is not rebuilt for it");
    }

    [Fact]
    public async Task An_unreadable_row_table_stops_nothing()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);
        Disable();
        store.Fails = true;

        await reconciler.Invoking(r => r.ReconcileAsync(null, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        manager.IsInstanceRunning(_instanceId).Should().BeTrue("a pass that could not read the rows acts on nothing");

        store.Fails = false;
        (await reconciler.ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(1);
        await manager.SettledAsync(_instanceId);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task An_instance_this_replica_never_started_is_left_to_recovery()
    {
        var manager = Manager();

        (await Reconciler(manager).ReconcileAsync(null, CancellationToken.None)).Acted.Should().Be(0);

        Starts.Should().Be(0);
    }

    [Fact]
    public async Task A_faulted_instance_whose_row_is_disabled_stops_reading_faulted()
    {
        var manager = Manager();
        var reconciler = Reconciler(manager);
        failStarts = true;
        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Faulted);

        await reconciler.ReconcileAsync(null, CancellationToken.None);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Faulted, "its row is still enabled");

        Disable();
        var outcome = await reconciler.ReconcileAsync(null, CancellationToken.None);
        await manager.SettledAsync(_instanceId);

        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
        outcome.Acted.Should().Be(0, "clearing a fault is not a stop: this replica ran no copy to converge");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        return condition();
    }

    private sealed class PassDriver(IRunningPluginInstances instances, RowStore rows)
    {
        private readonly PluginInstanceRowReconciler inner =
            new(instances, NullLogger<PluginInstanceRowReconciler>.Instance);

        public async Task<PluginInstanceRowOutcome> ReconcileAsync(Guid? instanceId, CancellationToken ct)
        {
            var ids = instances.PendingStarts().Concat(instances.RunningRevisions().Select(revision => revision.InstanceId))
                .Concat(instances.FaultedNotRunning()).Distinct().ToList();
            var stored = await rows.LoadAsync(ids, ct);
            var readSeq = instances.NextReadSequence();
            var state = Reeve.Infrastructure.Plugins.Cluster.PluginInstanceState.Build(
                stored.Select(pair => (pair.Key, pair.Value.PluginTypeId, pair.Value.IsEnabled, pair.Value.ConfigRevision)), null);
            return await inner.ReconcileFromStateAsync(state, readSeq, _ => true, ct);
        }
    }

    private sealed class HoldsAfterStamp(IRunningPluginInstances inner) : IRunningPluginInstances
    {
        private readonly ManualResetEventSlim release = new(false);

        public volatile bool Stamped;

        public void Release() => release.Set();

        public long NextReadSequence()
        {
            var stamp = inner.NextReadSequence();
            Stamped = true;
            release.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the test releases the pass");
            return stamp;
        }

        public IReadOnlyList<RunningInstanceRevision> RunningRevisions() => inner.RunningRevisions();

        public IReadOnlyCollection<Guid> FaultedNotRunning() => inner.FaultedNotRunning();
        public IReadOnlyCollection<Guid> PendingStarts() => inner.PendingStarts();

        public bool TryRequestStopIfStale(Guid instanceId, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion) =>
            inner.TryRequestStopIfStale(instanceId, readSeq, out completion);

        public bool TryRequestRestartIfBehind(
            Guid instanceId, long storedRevision, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion) =>
            inner.TryRequestRestartIfBehind(instanceId, storedRevision, readSeq, out completion);

        public void RequestForget(Guid instanceId) => inner.RequestForget(instanceId);
    }

    private sealed class RowStore(IServiceScopeFactory scopeFactory) : IPluginInstanceRowStore
    {
        public volatile bool Fails;
        public volatile bool Entered;
        public volatile bool Read;
        private readonly TaskCompletionSource startReadHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile TaskCompletionSource? hold;
        private volatile TaskCompletionSource? holdAfterRead;
        private volatile TaskCompletionSource? holdStartReadsUntil;

        public void Hold(TaskCompletionSource gate) => hold = gate;

        public void HoldAfterRead(TaskCompletionSource gate) => holdAfterRead = gate;

        public void HoldStartReadsUntil(TaskCompletionSource gate) => holdStartReadsUntil = gate;

        public Task WaitForStartEntryAsync() => startReadHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public async Task<PluginInstanceRow?> LoadForStartAsync(Guid id, Reeve.Cluster.IGeneration? generation, CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == id, ct);
            PluginInstanceRow? snapshot = row is null ? null : new PluginInstanceRow(row.PluginTypeId, row.IsEnabled, row.ConfigRevision);
            if (holdStartReadsUntil is { } gate)
            {
                startReadHeld.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            return snapshot;
        }

        public async Task WaitForEntryAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline && !Entered)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10));
            }

            Entered.Should().BeTrue("a pass has to be inside its row read before the other actor is started");
        }

        public async Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var rows = await db.PluginInstances.AsNoTracking().Where(p => p.IsEnabled)
                .Select(p => new { p.Id, p.PluginTypeId }).ToListAsync(ct);
            return rows.Select(row => (row.Id, row.PluginTypeId)).ToList();
        }

        internal async Task<IReadOnlyDictionary<Guid, PluginInstanceRow>> LoadAsync(
            IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            if (Fails)
            {
                throw new InvalidOperationException("the instance table is unreadable");
            }

            Entered = true;
            if (hold is { } gate)
            {
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var rows = await db.PluginInstances.AsNoTracking()
                .Where(p => ids.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => new PluginInstanceRow(p.PluginTypeId, p.IsEnabled, p.ConfigRevision), ct);
            Read = true;
            if (holdAfterRead is { } after)
            {
                await after.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            return rows;
        }
    }

    private sealed class CountingFactory(
        Func<bool> failStarts,
        List<CountingPlugin> created,
        Func<TaskCompletionSource?> startGate,
        Func<TaskCompletionSource?> stopGate) : IPluginFactory
    {
        public string PluginTypeId => TypeId;

        public string DisplayName => "Counting";

        public string Description => "Counts starts and can refuse one.";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            var plugin = new CountingPlugin(failStarts, startGate, stopGate);
            created.Add(plugin);
            return plugin;
        }
    }

    private sealed class CountingPlugin(
        Func<bool> failStart, Func<TaskCompletionSource?> startGate, Func<TaskCompletionSource?> stopGate) : IReevePlugin
    {
        private int starts;
        private int stops;

        public int Starts => Volatile.Read(ref starts);

        public bool Stopped => Volatile.Read(ref stops) > 0;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref starts);
            if (failStart())
            {
                throw new InvalidOperationException("start refused");
            }

            if (startGate() is { } gate)
            {
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref stops);
            if (stopGate() is { } gate)
            {
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        public PluginHealthReport GetHealth() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

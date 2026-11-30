using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertRegistryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_new_raise_stores_every_column_the_record_carries()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var request = Issue(instance, "stuck", IssueSeverity.Warning, T0, new AlertPayload("msg", "hint", "flow", "https://docs.example/x", "{\"a\":1}"));

        await Registry(db).RaiseAsync(request);

        var row = await Read(db).SingleAsync();
        row.Fingerprint.Should().Be(request.Fingerprint.Hash);
        row.Kind.Should().Be("plugin.issue");
        row.PluginInstanceId.Should().Be(instance);
        row.ParametersJson.Should().Contain("stuck");
        (row.Message, row.FixHint, row.RepairFlowId, row.DocsUrl).Should().Be(("msg", "hint", "flow", "https://docs.example/x"));
        row.MetadataJson.Should().Contain("\"a\"");
        (row.State, row.Active, row.Occurrence, row.OccurrenceCount, row.AttentionEpoch).Should().Be((AlertState.Open, true, 1, 1, 1));
        row.FirstSeenAtUtc.Should().Be(T0);
        row.LastSeenAtUtc.Should().Be(T0);
    }

    [Fact]
    public async Task A_clear_conditional_on_no_later_sighting_is_refused_for_a_newer_alert_and_a_plain_clear_still_clears()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var request = Condition("vol-late", T0.AddSeconds(30));
        await store.RaiseAsync(request);

        (await store.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(40), unlessSeenAfter: T0.AddSeconds(10))).Should().BeFalse();
        (await Read(db).SingleAsync()).Active.Should().BeTrue();

        (await store.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(10))).Should().BeTrue();
        (await Read(db).SingleAsync()).Active.Should().BeFalse();
    }

    [Fact]
    public async Task A_raise_only_while_open_changes_an_open_alert_and_never_reopens_a_resolved_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var request = Issue(instance, "workload.crash_loop", IssueSeverity.Warning, T0);
        await store.RaiseAsync(request);

        await store.RaiseAsync(request with { Severity = IssueSeverity.Info, RaisedAtUtc = T0.AddSeconds(5), OnlyWhileOpen = true });
        (await Read(db).SingleAsync()).Severity.Should().Be(IssueSeverity.Info);

        await store.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(10));
        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(20), OnlyWhileOpen = true });
        var resolved = await Read(db).SingleAsync();
        (resolved.State, resolved.Occurrence).Should().Be((AlertState.Resolved, 1));
    }

    [Fact]
    public async Task A_condition_refresh_does_not_grow_the_count_and_a_reopened_condition_is_a_new_occurrence()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var request = Condition("vol-1", T0);

        await store.RaiseAsync(request);
        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(5) }, 7);
        var open = await Read(db).SingleAsync();
        open.OccurrenceCount.Should().Be(1);
        open.LastSeenAtUtc.Should().Be(T0.AddSeconds(5));

        (await store.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(10))).Should().BeTrue();
        var resolved = await Read(db).SingleAsync();
        (resolved.State, resolved.Active, resolved.ResolvedAtUtc).Should().Be((AlertState.Resolved, false, T0.AddSeconds(10)));

        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(20) });
        var reopened = await Read(db).SingleAsync();
        (reopened.State, reopened.Occurrence, reopened.OccurrenceCount, reopened.AttentionEpoch).Should().Be((AlertState.Open, 2, 2, 2));
        reopened.ResolvedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Repeated_replica_conflict_publishes_leave_one_open_fingerprint()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var services = Services(db.Database.GetConnectionString()!);
        var registry = new CoalescingAlertRegistry(services.GetRequiredService<IServiceScopeFactory>(), NewBuffer());
        var request = ReplicaConflict("reeve-0", T0);

        await registry.RaiseAsync(request);
        await registry.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(5) });
        await registry.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(10) });

        var rows = await Read(db).Where(row => row.Fingerprint == request.Fingerprint.Hash).ToListAsync();
        rows.Should().ContainSingle();
        (rows[0].State, rows[0].Active, rows[0].OccurrenceCount, rows[0].LastSeenAtUtc)
            .Should().Be((AlertState.Open, true, 1, T0.AddSeconds(10)));
    }

    [Fact]
    public async Task Event_raises_add_their_delta_and_clearing_an_unacknowledged_event_leaves_it_open()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var request = Event("host-a", T0);

        await store.RaiseAsync(request);
        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddMinutes(1) }, 3);
        await store.ClearAsync(request.Fingerprint.Hash, T0.AddMinutes(2));

        var row = await Read(db).SingleAsync();
        (row.OccurrenceCount, row.FirstSeenAtUtc, row.LastSeenAtUtc).Should().Be((4, T0, T0.AddMinutes(1)));
        (row.State, row.Active).Should().Be((AlertState.Open, false));
    }

    [Fact]
    public async Task Acknowledging_an_inactive_event_resolves_it_and_records_who_and_when()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = Guid.NewGuid();
        await db.SeedUserAsync(user);
        var store = Registry(db);
        var request = Event("host-b", T0);
        await store.RaiseAsync(request);
        await store.ClearAsync(request.Fingerprint.Hash, T0.AddMinutes(1));

        (await store.AcknowledgeAsync(request.Fingerprint.Hash, user, T0.AddMinutes(2))).Should().BeTrue();

        var row = await Read(db).SingleAsync();
        (row.State, row.AcknowledgedBy, row.AcknowledgedAtUtc, row.AcknowledgedOccurrence).Should().Be((AlertState.Resolved, user, T0.AddMinutes(2), 1));
    }

    [Fact]
    public async Task A_severity_above_the_acknowledgement_needs_attention_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = Guid.NewGuid();
        var instance = Guid.NewGuid();
        await db.SeedUserAsync(user);
        db.SeedPluginInstance(instance);
        var store = Registry(db);
        await store.RaiseAsync(Issue(instance, "code", IssueSeverity.Warning, T0));
        var hash = Issue(instance, "code", IssueSeverity.Warning, T0).Fingerprint.Hash;
        await store.AcknowledgeAsync(hash, user, T0.AddMinutes(1));

        await store.RaiseAsync(Issue(instance, "code", IssueSeverity.Critical, T0.AddMinutes(2)));

        var row = await Read(db).SingleAsync();
        (row.AttentionEpoch, row.Severity, row.AcknowledgedSeverity).Should().Be((2, IssueSeverity.Critical, IssueSeverity.Warning));
    }

    [Fact]
    public async Task Snooze_and_silence_store_who_when_and_the_plugin_instance_and_survive_a_purge_of_the_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = Guid.NewGuid();
        var instance = Guid.NewGuid();
        await db.SeedUserAsync(user);
        db.SeedPluginInstance(instance);
        var store = Registry(db);
        var request = Issue(instance, "code", IssueSeverity.Error, T0);
        var hash = request.Fingerprint.Hash;
        await store.RaiseAsync(request);

        (await store.SnoozeAsync(hash, TimeSpan.FromDays(1), user, "later", T0.AddMinutes(1))).Should().BeTrue();
        (await store.SilenceAsync(hash, user, "never", T0.AddMinutes(2))).Should().BeTrue();

        var snoozed = await db.AlertSuppressions.AsNoTracking().SingleAsync(x => x.Mode == AlertSuppressionMode.Snoozed);
        var silenced = await db.AlertSuppressions.AsNoTracking().SingleAsync(x => x.Mode == AlertSuppressionMode.Silenced);
        foreach (var row in new[] { snoozed, silenced })
        {
            row.Severity.Should().Be(IssueSeverity.Error);
            row.SetBy.Should().Be(user);
            row.PluginInstanceId.Should().Be(instance);
        }

        (snoozed.Note, snoozed.UntilUtc, snoozed.SetAtUtc).Should().Be(("later", T0.AddMinutes(1).AddDays(1), T0.AddMinutes(1)));
        (silenced.Note, silenced.UntilUtc, silenced.SetAtUtc).Should().Be(("never", null, T0.AddMinutes(2)));

        await store.ClearAsync(hash, T0.AddMinutes(3));
        var result = await store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddDays(40));
        result.AlertsPurged.Should().Be(1);
        (await Read(db).CountAsync()).Should().Be(0);
        (await db.AlertSuppressions.AsNoTracking().CountAsync(x => x.Mode == AlertSuppressionMode.Silenced)).Should().Be(1);

        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddDays(41) });
        var again = await Read(db).SingleAsync();
        var suppressions = await db.AlertSuppressions.AsNoTracking().Select(x => x.ToRecord()).ToListAsync();
        AlertRules.NeedsAttention(again.ToRecord(), suppressions, T0.AddDays(41)).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_suppression_returns_the_alert_to_attention_with_a_new_epoch()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var request = Condition("vol-2", T0);
        await store.RaiseAsync(request);
        await store.SilenceAsync(request.Fingerprint.Hash, null, null, T0.AddMinutes(1));
        (await Read(db).SingleAsync()).AttentionEpoch.Should().Be(1);

        (await store.RemoveSuppressionAsync(request.Fingerprint.Hash, AlertSuppressionMode.Silenced, T0.AddMinutes(2))).Should().BeTrue();
        (await store.RemoveSuppressionAsync(request.Fingerprint.Hash, AlertSuppressionMode.Silenced, T0.AddMinutes(3))).Should().BeFalse();

        (await Read(db).SingleAsync()).AttentionEpoch.Should().Be(2);
        (await db.AlertSuppressions.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Maintenance_expires_a_snooze_and_brings_the_alert_back_to_attention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var request = Condition("vol-3", T0);
        await store.RaiseAsync(request);
        await store.SnoozeAsync(request.Fingerprint.Hash, TimeSpan.FromHours(1), null, null, T0);

        var early = await store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddMinutes(30));
        early.SnoozesExpired.Should().Be(0);
        var late = await store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddHours(2));

        late.SnoozesExpired.Should().Be(1);
        (await db.AlertSuppressions.AsNoTracking().CountAsync()).Should().Be(0);
        (await Read(db).SingleAsync()).AttentionEpoch.Should().Be(2);
    }

    [Fact]
    public async Task Maintenance_purges_only_inactive_rows_older_than_the_retention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var stillActive = Condition("vol-active", T0);
        var oldInactive = Event("old-inactive", T0);
        var recentInactive = Event("recent-inactive", T0.AddDays(35));
        foreach (var request in new[] { stillActive, oldInactive, recentInactive }) await store.RaiseAsync(request);
        await store.ClearAsync(oldInactive.Fingerprint.Hash, T0.AddMinutes(1));
        await store.ClearAsync(recentInactive.Fingerprint.Hash, T0.AddDays(35).AddMinutes(1));

        var result = await store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddDays(40));

        result.AlertsPurged.Should().Be(1);
        (await Read(db).Select(x => x.Fingerprint).ToListAsync()).Should().BeEquivalentTo(
            [stillActive.Fingerprint.Hash, recentInactive.Fingerprint.Hash]);
    }

    [Fact]
    public async Task Subscribers_are_told_after_the_commit_and_only_when_what_a_viewer_sees_changed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var notifier = new CommittedStateNotifier(db.Database.GetConnectionString()!);
        var store = new EfAlertRegistry(db, notifier);
        var request = Condition("notify", T0);
        var hash = request.Fingerprint.Hash;

        await store.RaiseAsync(request);
        notifier.Seen.Should().ContainSingle().Which.Should().Be((request.Fingerprint.Kind, true));

        await store.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(5) });
        notifier.Seen.Should().HaveCount(1, "a refresh that changes nothing a viewer sees is not announced");

        await store.SilenceAsync(hash, null, null, T0.AddSeconds(6));
        notifier.Seen.Should().HaveCount(2);

        await store.ClearAsync(hash, T0.AddSeconds(7));
        notifier.Seen.Should().HaveCount(3);

        await store.ClearAsync(hash, T0.AddSeconds(8));
        await store.AcknowledgeAsync(Condition("absent", T0).Fingerprint.Hash, Guid.NewGuid(), T0);
        notifier.Seen.Should().HaveCount(3, "an operation that changes nothing, or finds no alert, announces nothing");
    }

    private sealed class CommittedStateNotifier(string connection) : IAlertChangeNotifier
    {
        public List<(string Kind, bool Committed)> Seen { get; } = [];

        public async Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default)
        {
            await using var other = NewContext(connection);
            Seen.Add((change.Kind, await other.AlertRows.AnyAsync(row => row.Id == change.AlertId, cancellationToken)));
        }
    }

    [Fact]
    public async Task A_caller_that_gives_up_after_the_commit_still_gets_its_result_and_a_failing_push_changes_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = Guid.NewGuid();
        await db.SeedUserAsync(user);
        var request = Event("aborted", T0);
        await Registry(db).RaiseAsync(request);
        using var aborted = new CancellationTokenSource();
        var store = new EfAlertRegistry(db, new AbortingNotifier(aborted));

        var done = await store.AcknowledgeAsync(request.Fingerprint.Hash, user, T0, aborted.Token);

        done.Should().BeTrue();
        (await Read(db).SingleAsync()).AcknowledgedOccurrence.Should().Be(1);
        await new EfAlertRegistry(db, new ThrowingNotifier()).SilenceAsync(request.Fingerprint.Hash, null, null, T0).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Acknowledging_removing_a_snooze_and_a_snooze_running_out_are_each_announced()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = Guid.NewGuid();
        await db.SeedUserAsync(user);
        var a = Condition("p5-a", T0);
        var b = Condition("p5-b", T0);
        var c = Condition("p5-c", T0);
        var recorder = new CommittedStateNotifier(db.Database.GetConnectionString()!);
        var store = new EfAlertRegistry(db, recorder);
        foreach (var request in new[] { a, b, c }) await store.RaiseAsync(request);
        recorder.Seen.Clear();

        await store.AcknowledgeAsync(a.Fingerprint.Hash, user, T0.AddMinutes(1));
        recorder.Seen.Should().HaveCount(1, "an acknowledgement changes what a viewer sees");

        await store.SnoozeAsync(b.Fingerprint.Hash, TimeSpan.FromHours(1), null, null, T0.AddMinutes(1));
        recorder.Seen.Clear();
        await store.RemoveSuppressionAsync(b.Fingerprint.Hash, AlertSuppressionMode.Snoozed, T0.AddMinutes(2));
        recorder.Seen.Should().HaveCount(1, "removing a snooze changes what a viewer sees");

        await store.SnoozeAsync(c.Fingerprint.Hash, TimeSpan.FromHours(1), null, null, T0.AddMinutes(1));
        recorder.Seen.Clear();
        await store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddHours(2));
        recorder.Seen.Should().HaveCount(1, "a snooze running out changes what a viewer sees");
    }

    private sealed class AbortingNotifier(CancellationTokenSource source) : IAlertChangeNotifier
    {
        public Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingNotifier : IAlertChangeNotifier
    {
        public Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default) => throw new InvalidOperationException("push failed");
    }

    [Fact]
    public async Task Operations_on_a_missing_fingerprint_report_nothing_done()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var missing = Condition("none", T0).Fingerprint.Hash;

        (await store.ClearAsync(missing, T0)).Should().BeFalse();
        (await store.AcknowledgeAsync(missing, Guid.NewGuid(), T0)).Should().BeFalse();
        (await store.SnoozeAsync(missing, TimeSpan.FromHours(1), null, null, T0)).Should().BeFalse();
        (await store.SilenceAsync(missing, null, null, T0)).Should().BeFalse();
        (await store.RemoveSuppressionAsync(missing, AlertSuppressionMode.Snoozed, T0)).Should().BeFalse();
    }

    [Fact]
    public async Task Raising_for_a_deleted_plugin_instance_is_dropped_without_failing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        await Registry(db).RaiseAsync(Issue(Guid.NewGuid(), "code", IssueSeverity.Error, T0));

        (await Read(db).CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_context_that_read_the_row_earlier_still_decides_from_the_current_data()
    {
        await using var first = await TestDbContextFactory.CreateAsync();
        await using var second = NewContext(first.Database.GetConnectionString()!);
        var request = Event("shared", T0);
        await Registry(first).RaiseAsync(request);
        _ = await first.AlertRows.SingleAsync();

        await Registry(second).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(1) }, 2);
        await Registry(first).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(2) });

        (await Read(second).SingleAsync()).OccurrenceCount.Should().Be(4);
    }

    [Fact]
    public async Task Concurrent_raises_create_one_row_and_keep_every_increment()
    {
        await using var setup = await TestDbContextFactory.CreateAsync();
        var connection = setup.Database.GetConnectionString()!;
        var request = Event("concurrent", T0);
        using var start = new ManualResetEventSlim();
        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var db = NewContext(connection);
            start.Wait();
            await Registry(db).RaiseAsync(request, 1);
        })).ToArray();
        start.Set();
        await Task.WhenAll(calls);

        var rows = await Read(setup).ToListAsync();
        rows.Should().ContainSingle().Which.OccurrenceCount.Should().Be(8);
    }

    [Fact]
    public async Task Every_write_path_waits_for_the_fingerprint_lock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connection = db.Database.GetConnectionString()!;
        var user = Guid.NewGuid();
        await db.SeedUserAsync(user);
        var request = Condition("locked", T0);
        var hash = request.Fingerprint.Hash;
        await Registry(db).RaiseAsync(request);
        await Registry(db).SnoozeAsync(hash, TimeSpan.FromHours(1), null, null, T0);
        await Registry(db).SilenceAsync(hash, null, null, T0);
        var expiredEvent = Event("locked-old", T0);
        await Registry(db).RaiseAsync(expiredEvent);
        await Registry(db).ClearAsync(expiredEvent.Fingerprint.Hash, T0.AddMinutes(1));
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var intent = Guid.NewGuid();
        var roll = Roll(instance, "locked", RollMetadata(intent));
        await Registry(db).RaiseAsync(roll);

        var paths = new Dictionary<string, (string Fingerprint, Func<EfAlertRegistry, Task> Run)>
        {
            ["roll clear"] = (roll.Fingerprint.Hash, store => store.ClearRollAsync(roll.Fingerprint.Hash, intent, T0.AddMinutes(5))),
            ["raise"] = (hash, store => store.RaiseAsync(request with { RaisedAtUtc = T0.AddMinutes(5) })),
            ["clear"] = (hash, store => store.ClearAsync(hash, T0.AddMinutes(5))),
            ["acknowledge"] = (hash, store => store.AcknowledgeAsync(hash, user, T0.AddMinutes(5))),
            ["snooze expiry"] = (hash, store => store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddHours(2))),
            ["snooze"] = (hash, store => store.SnoozeAsync(hash, TimeSpan.FromDays(1), null, null, T0.AddMinutes(5))),
            ["silence"] = (hash, store => store.SilenceAsync(hash, null, null, T0.AddMinutes(5))),
            ["unsilence"] = (hash, store => store.RemoveSuppressionAsync(hash, AlertSuppressionMode.Silenced, T0.AddMinutes(5))),
            ["purge"] = (expiredEvent.Fingerprint.Hash, store => store.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddDays(40)))
        };

        foreach (var (name, path) in paths)
        {
            await using var holder = new NpgsqlConnection(connection);
            await holder.OpenAsync();
            await using var transaction = await holder.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@fingerprint, 0))", holder, transaction))
            {
                command.Parameters.AddWithValue("fingerprint", path.Fingerprint);
                await command.ExecuteScalarAsync();
            }

            await using var other = NewContext(connection);
            var running = Task.Run(() => path.Run(Registry(other)));
            await Task.Delay(300);
            running.IsCompleted.Should().BeFalse($"{name} must wait for the fingerprint lock");
            await transaction.CommitAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task A_silence_at_warning_does_not_cover_a_later_critical_raise()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var store = Registry(db);
        var warning = Issue(instance, "sev", IssueSeverity.Warning, T0);
        await store.RaiseAsync(warning);
        await store.SilenceAsync(warning.Fingerprint.Hash, null, null, T0.AddMinutes(1));
        (await Read(db).SingleAsync()).AttentionEpoch.Should().Be(1);

        await store.RaiseAsync(Issue(instance, "sev", IssueSeverity.Critical, T0.AddMinutes(2)));

        (await Read(db).SingleAsync()).AttentionEpoch.Should().Be(2);
    }

    [Fact]
    public async Task A_silence_at_critical_covers_the_same_fingerprint_raised_again_at_warning()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var store = Registry(db);
        var critical = Issue(instance, "sev", IssueSeverity.Critical, T0);
        await store.RaiseAsync(critical);
        await store.SilenceAsync(critical.Fingerprint.Hash, null, null, T0.AddMinutes(1));
        await store.ClearAsync(critical.Fingerprint.Hash, T0.AddMinutes(2));

        await store.RaiseAsync(Issue(instance, "sev", IssueSeverity.Warning, T0.AddMinutes(3)));

        var row = await Read(db).SingleAsync();
        (row.Occurrence, row.AttentionEpoch, row.Severity).Should().Be((2, 1, IssueSeverity.Warning));
    }

    [Fact]
    public async Task Purge_leaves_a_row_that_became_active_while_it_waited_for_the_lock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connection = db.Database.GetConnectionString()!;
        var request = Event("recheck-purge", T0);
        var hash = request.Fingerprint.Hash;
        await Registry(db).RaiseAsync(request);
        await Registry(db).ClearAsync(hash, T0.AddMinutes(1));

        await using var holder = await HoldLockAsync(connection, hash);
        await using var other = NewContext(connection);
        var running = Task.Run(() => Registry(other).RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddDays(40)));
        await WaitForLockWaiterAsync(connection, running);
        await ExecuteAsync(holder, "UPDATE core.alerts SET active = true, last_seen_at_utc = @at WHERE fingerprint = @f", hash, T0.AddDays(39));
        await holder.Transaction.CommitAsync();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(30));

        result.AlertsPurged.Should().Be(0);
        (await Read(db).CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Snooze_expiry_leaves_a_snooze_that_was_extended_while_it_waited_for_the_lock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connection = db.Database.GetConnectionString()!;
        var request = Condition("recheck-snooze", T0);
        var hash = request.Fingerprint.Hash;
        await Registry(db).RaiseAsync(request);
        await Registry(db).SnoozeAsync(hash, TimeSpan.FromHours(1), null, null, T0);

        await using var holder = await HoldLockAsync(connection, hash);
        await using var other = NewContext(connection);
        var running = Task.Run(() => Registry(other).RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddHours(2)));
        await WaitForLockWaiterAsync(connection, running);
        await ExecuteAsync(holder, "UPDATE core.alert_suppressions SET until_utc = @at WHERE fingerprint = @f AND mode = 'Snoozed'", hash, T0.AddDays(1));
        await holder.Transaction.CommitAsync();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(30));

        result.SnoozesExpired.Should().Be(0);
        (await db.AlertSuppressions.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_condition_clear_on_another_replica_is_not_reopened_by_an_older_raise_of_the_first_replica()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var services = Services(db.Database.GetConnectionString()!);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var replicaA = new CoalescingAlertRegistry(scopes, NewBuffer());
        var replicaB = new CoalescingAlertRegistry(scopes, NewBuffer());
        var condition = Condition("cross-replica", T0);
        await replicaA.RaiseAsync(condition);

        await replicaA.RaiseAsync(condition with { RaisedAtUtc = T0.AddSeconds(5) });
        (await replicaB.ClearAsync(condition.Fingerprint.Hash, T0.AddSeconds(8))).Should().BeTrue();
        await replicaA.FlushAsync(CancellationToken.None);

        var row = await Read(db).SingleAsync();
        (row.State, row.Occurrence).Should().Be((AlertState.Resolved, 1));
    }

    [Fact]
    public async Task A_buffered_event_raise_is_written_before_an_explicit_clear_of_its_fingerprint()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var services = Services(db.Database.GetConnectionString()!);
        var registry = new CoalescingAlertRegistry(services.GetRequiredService<IServiceScopeFactory>(), NewBuffer());
        var request = Event("buffered-clear", T0);

        await registry.RaiseAsync(request, 3);
        (await registry.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(1))).Should().BeTrue();
        await registry.FlushAsync(CancellationToken.None);

        var row = await Read(db).SingleAsync();
        (row.OccurrenceCount, row.Active).Should().Be((3, false));
    }

    [Fact]
    public async Task A_buffered_raise_the_store_refuses_does_not_block_a_clear_of_another_fingerprint()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var services = Services(db.Database.GetConnectionString()!);
        var registry = new CoalescingAlertRegistry(services.GetRequiredService<IServiceScopeFactory>(), NewBuffer());
        var good = Condition("refused-good", T0);
        await registry.RaiseAsync(good);
        var refused = Event("refused-bad", T0) with { Payload = new AlertPayload("message", null, null, null, "{\"a\":\"\\u0000\"}") };
        await registry.RaiseAsync(refused);

        (await registry.ClearAsync(good.Fingerprint.Hash, T0.AddSeconds(1))).Should().BeTrue();
        await registry.FlushAsync(CancellationToken.None);

        (await Read(db).SingleAsync(x => x.Fingerprint == good.Fingerprint.Hash)).State.Should().Be(AlertState.Resolved);
        (await Read(db).CountAsync(x => x.Fingerprint == refused.Fingerprint.Hash)).Should().Be(0);
    }

    [Fact]
    public async Task Stopping_the_flush_service_writes_the_buffered_raises()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var services = Services(db.Database.GetConnectionString()!);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var registry = new CoalescingAlertRegistry(scopes, NewBuffer());
        using var service = new AlertRaiseFlushHostedService(registry, NullLogger<AlertRaiseFlushHostedService>.Instance);

        await registry.RaiseAsync(Event("shutdown", T0), 3);
        await service.StopAsync(CancellationToken.None);

        (await Read(db).SingleAsync()).OccurrenceCount.Should().Be(3);
    }

    [Fact]
    public async Task A_roll_clear_resolves_only_the_row_that_records_that_intent()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var store = Registry(db);
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();

        var current = Roll(instance, "web", RollMetadata(newer));
        await store.RaiseAsync(current);
        (await store.ClearRollAsync(current.Fingerprint.Hash, older, T0.AddSeconds(1))).Should().BeFalse();
        (await RowOf(db, current)).State.Should().Be(AlertState.Open);
        (await store.ClearRollAsync(current.Fingerprint.Hash, newer, T0.AddSeconds(2))).Should().BeTrue();
        (await RowOf(db, current)).State.Should().Be(AlertState.Resolved);

        var withoutIntent = Roll(instance, "worker", "{\"pluginTypeId\":\"p\",\"targetVersion\":\"1.2.3\",\"replicaId\":\"r1\"}");
        await store.RaiseAsync(withoutIntent);
        (await store.ClearRollAsync(withoutIntent.Fingerprint.Hash, older, T0.AddSeconds(3))).Should().BeFalse();
        (await RowOf(db, withoutIntent)).State.Should().Be(AlertState.Open);

        var noMetadata = Roll(instance, "bare", null);
        await store.RaiseAsync(noMetadata);
        (await store.ClearRollAsync(noMetadata.Fingerprint.Hash, older, T0.AddSeconds(4))).Should().BeFalse();
        (await RowOf(db, noMetadata)).State.Should().Be(AlertState.Open);

        var unreadable = Roll(instance, "broken", "{\"intentId\":\"not-a-guid\"}");
        await store.RaiseAsync(unreadable);
        (await store.ClearRollAsync(unreadable.Fingerprint.Hash, older, T0.AddSeconds(5))).Should().BeFalse();
        (await RowOf(db, unreadable)).State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_roll_clear_leaves_an_alert_of_another_kind_open()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Registry(db);
        var other = Condition("roll-clear-other-kind", T0);
        await store.RaiseAsync(other);

        (await store.ClearRollAsync(other.Fingerprint.Hash, Guid.NewGuid(), T0.AddSeconds(1))).Should().BeFalse();

        (await RowOf(db, other)).State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task An_older_roll_clear_waiting_behind_a_newer_raise_leaves_the_alert_open()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connection = db.Database.GetConnectionString()!;
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var request = Roll(instance, "web", RollMetadata(older));
        var hash = request.Fingerprint.Hash;
        await Registry(db).RaiseAsync(request);

        await using var holder = await HoldLockAsync(connection, hash);
        await using (var command = new NpgsqlCommand(
            "UPDATE core.alerts SET metadata_json = CAST(@m AS jsonb) WHERE fingerprint = @f", holder.Connection, holder.Transaction))
        {
            command.Parameters.AddWithValue("f", hash);
            command.Parameters.AddWithValue("m", RollMetadata(newer));
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await using var other = NewContext(connection);
        var running = Task.Run(() => Registry(other).ClearRollAsync(hash, older, T0.AddSeconds(5)));
        await WaitForLockWaiterAsync(connection, running);
        await holder.Transaction.CommitAsync();
        var cleared = await running.WaitAsync(TimeSpan.FromSeconds(30));

        cleared.Should().BeFalse();
        var row = await RowOf(db, request);
        row.State.Should().Be(AlertState.Open);
        row.MetadataJson.Should().Contain(newer.ToString("D"));
    }

    [Fact]
    public async Task The_coalescing_layer_forwards_a_roll_clear_with_its_intent()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        await using var services = Services(db.Database.GetConnectionString()!);
        var registry = new CoalescingAlertRegistry(services.GetRequiredService<IServiceScopeFactory>(), NewBuffer());
        var intent = Guid.NewGuid();
        var request = Roll(instance, "web", RollMetadata(intent));
        await registry.RaiseAsync(request);

        (await registry.ClearRollAsync(request.Fingerprint.Hash, Guid.NewGuid(), T0.AddSeconds(1))).Should().BeFalse();
        (await RowOf(db, request)).State.Should().Be(AlertState.Open);
        (await registry.ClearRollAsync(request.Fingerprint.Hash, intent, T0.AddSeconds(2))).Should().BeTrue();
        (await RowOf(db, request)).State.Should().Be(AlertState.Resolved);
    }

    private static AlertRaiseBuffer NewBuffer() => new(NullLogger<AlertRaiseBuffer>.Instance);

    private static ServiceProvider Services(string connection)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext(connection));
        services.AddSingleton(Substitute.For<IAlertChangeNotifier>());
        services.AddScoped<EfAlertRegistry>();
        services.AddKeyedScoped<IAlertRegistry>(CoalescingAlertRegistry.StoreKey, (sp, _) => sp.GetRequiredService<EfAlertRegistry>());
        return services.BuildServiceProvider();
    }

    private sealed class LockHolder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = connection;
        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private static async Task<LockHolder> HoldLockAsync(string connectionString, string fingerprint)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@f, 0))", connection, transaction);
        command.Parameters.AddWithValue("f", fingerprint);
        await command.ExecuteScalarAsync();
        return new LockHolder(connection, transaction);
    }

    private static async Task ExecuteAsync(LockHolder holder, string sql, string fingerprint, DateTimeOffset at)
    {
        await using var command = new NpgsqlCommand(sql, holder.Connection, holder.Transaction);
        command.Parameters.AddWithValue("f", fingerprint);
        command.Parameters.AddWithValue("at", at);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task WaitForLockWaiterAsync(string connectionString, Task running)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        for (var attempt = 0; attempt < 200 && !running.IsCompleted; attempt++)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database " +
                "WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()", connection);
            if ((long)(await command.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(50);
        }

        throw new InvalidOperationException("The maintenance pass never waited on the fingerprint lock.");
    }

    private static EfAlertRegistry Registry(ReeveDbContext db) => new(db, Substitute.For<IAlertChangeNotifier>());

    private static IQueryable<AlertRow> Read(ReeveDbContext db) => db.AlertRows.AsNoTracking();

    private static ReeveDbContext NewContext(string connection) => new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connection).Options);

    private static AlertRaiseRequest Issue(Guid instance, string code, IssueSeverity severity, DateTimeOffset at, AlertPayload? payload = null) =>
        Request("plugin.issue", new Dictionary<string, string?> { ["pluginInstanceId"] = instance.ToString(), ["code"] = code }, severity, at, payload);

    private static AlertRaiseRequest Condition(string volume, DateTimeOffset at) =>
        Request("workload.volumes_awaiting_decision", new Dictionary<string, string?> { ["volumeId"] = volume }, IssueSeverity.Warning, at);

    private static AlertRaiseRequest Event(string host, DateTimeOffset at) =>
        Request("tls.certificate_rejected", new Dictionary<string, string?> { ["subsystem"] = "mqtt", ["host"] = host, ["issuer"] = "ca" },
            IssueSeverity.Error, at);

    private static AlertRaiseRequest ReplicaConflict(string replicaId, DateTimeOffset at) =>
        Request("cluster.replica_id_conflict", new Dictionary<string, string?> { ["replicaId"] = replicaId }, IssueSeverity.Error, at);

    private static AlertRaiseRequest Roll(Guid instance, string workload, string? metadata) =>
        new(PluginIssueAlerts.FingerprintOf(instance, $"workload.{workload}.module_swap_incomplete"), IssueSeverity.Warning,
            new AlertPayload("roll", null, null, null, metadata), T0);

    private static string RollMetadata(Guid intent) => $"{{\"intentId\":\"{intent:D}\",\"halted\":false}}";

    private static Task<AlertRow> RowOf(ReeveDbContext db, AlertRaiseRequest request) =>
        Read(db).SingleAsync(x => x.Fingerprint == request.Fingerprint.Hash);

    private static AlertRaiseRequest Request(string kindCode, Dictionary<string, string?> parameters, IssueSeverity severity,
        DateTimeOffset at, AlertPayload? payload = null) =>
        new(AlertFingerprint.Create(AlertKindCatalog.All[kindCode], parameters), severity, payload ?? new AlertPayload("message", null, null, null, null), at);
}

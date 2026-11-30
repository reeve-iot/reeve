using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertDeliveryOutboxTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_first_raise_at_threshold_enqueues_one_row_per_sink()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var sink1 = Guid.NewGuid();
        var sink2 = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        db.SeedPluginInstance(sink1);
        db.SeedPluginInstance(sink2);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink1, sink2]);

        await Registry(db).RaiseAsync(Issue(instance, "error-code", IssueSeverity.Error, T0));

        var rows = await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should().NotBeEmpty().And.AllSatisfy(r =>
        {
            r.State.Should().Be("Pending");
            r.Level.Should().Be("error");
            r.Occurrence.Should().Be(1);
            r.Severity.Should().Be(IssueSeverity.Error);
        });
        rows.Select(r => r.SinkInstanceId).Should().BeEquivalentTo([sink1, sink2]);
        var alert = await db.AlertRows.AsNoTracking().SingleAsync();
        alert.DeliveredOccurrence.Should().Be(1);
        alert.DeliveredSeverity.Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public async Task An_outage_alert_continuing_a_delivered_stuck_error_is_not_delivered_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Error);
        var registry = Registry(db);
        var stuck = Issue(instance, "workload.web.stuck", IssueSeverity.Error, T0);
        await registry.RaiseAsync(stuck);

        await registry.RaiseAsync(Issue(instance, "workload.web.unavailable", IssueSeverity.Error, T0.AddMinutes(1))
            with { Continues = [stuck.Fingerprint.Hash] });

        (await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync()).Should().ContainSingle()
            .Which.Fingerprint.Should().Be(stuck.Fingerprint.Hash);
        var outage = await db.AlertRows.AsNoTracking().SingleAsync(row => row.Fingerprint != stuck.Fingerprint.Hash);
        outage.DeliveredOccurrence.Should().Be(1);
        outage.DeliveredSeverity.Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public async Task An_outage_alert_continuing_a_delivered_warning_is_delivered_as_an_error()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var registry = Registry(db);
        var crashLoop = Issue(instance, "workload.web.crashloop", IssueSeverity.Warning, T0);
        await registry.RaiseAsync(crashLoop);

        await registry.RaiseAsync(Issue(instance, "workload.web.unavailable", IssueSeverity.Error, T0.AddMinutes(1))
            with { Continues = [crashLoop.Fingerprint.Hash] });

        (await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync()).Select(row => row.Severity)
            .Should().BeEquivalentTo([IssueSeverity.Warning, IssueSeverity.Error]);
    }

    [Fact]
    public async Task A_plugin_alert_is_titled_by_its_kind_and_attributed_to_its_instance()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(instance, displayName: "Hue Bridge");
        db.SeedPluginInstance(sink);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);

        await Registry(db).RaiseAsync(Issue(instance, "code", IssueSeverity.Error, T0));

        var row = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync();
        row.Title.Should().Be($"Hue Bridge: {AlertKindCatalog.All["plugin.issue"].DisplayName}");
        row.Message.Should().Be("message\n/app/system/alerts");
    }

    [Theory]
    [InlineData("secret_unreadable", "plugin.secret_unreadable", IssueSeverity.Error)]
    [InlineData("workload.a.module_swap_incomplete", "plugin.roll_incomplete", IssueSeverity.Warning)]
    [InlineData("workload.a.stuck", "workload.diagnostic", IssueSeverity.Warning)]
    [InlineData("workload.a.crashloop", "workload.diagnostic", IssueSeverity.Error)]
    public async Task Text_a_plugin_raised_is_attributed_to_its_instance_whatever_kind_its_code_maps_to(string code, string kind, IssueSeverity severity)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(instance, displayName: "Hue Bridge");
        db.SeedPluginInstance(sink);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);
        var request = Issue(instance, code, severity, T0);
        request.Fingerprint.Kind.Should().Be(kind);

        await Registry(db).RaiseAsync(request);

        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).Title.Should().Be($"Hue Bridge: {AlertKindCatalog.All[kind].DisplayName}");
    }

    [Fact]
    public async Task A_plugin_scoped_alert_the_host_raised_outside_the_issue_registry_is_titled_by_its_kind_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(instance, displayName: "Hue Bridge");
        db.SeedPluginInstance(sink);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);
        var kind = AlertKindCatalog.All["plugin.load_fault"];
        var request = new AlertRaiseRequest(
            AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["pluginInstanceId"] = instance.ToString("D") }),
            IssueSeverity.Error, new AlertPayload("'Hue Bridge' failed to start on replica-1: boom.", null, null, null, null), T0);

        await Registry(db).RaiseAsync(request);

        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).Title.Should().Be(kind.DisplayName);
    }

    [Fact]
    public async Task A_sink_deleted_while_a_raise_waits_does_not_fail_the_raise()
    {
        var database = $"adlock_{Guid.NewGuid():n}";
        await using var seed = await TestDbContextFactory.CreateAsync(database);
        var gone = Guid.NewGuid();
        seed.SeedPluginInstance(gone);
        await SeedSettingsAsync(seed, IssueSeverity.Warning, [gone]);
        await using var deleter = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        await using var raiser = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);

        await using var tx = await deleter.Database.BeginTransactionAsync();
        await deleter.PluginInstances.Where(x => x.Id == gone).ExecuteDeleteAsync();
        var raise = Task.Run(() => Registry(raiser).RaiseAsync(HostAlert(IssueSeverity.Warning, T0)));
        for (var i = 0; i < 100 && !raise.IsCompleted; i++)
        {
            var waiting = await seed.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync();
            if (waiting > 0) break;
            await Task.Delay(100);
        }
        raise.IsCompleted.Should().BeFalse("the raise must be blocked on the deleting transaction for the test to mean anything");
        await tx.CommitAsync();

        await raise;
        (await seed.AlertRows.AsNoTracking().CountAsync()).Should().Be(1);
        (await seed.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_host_alert_is_titled_by_its_kind_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(sink, displayName: "Phone");
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);

        var request = HostAlert(IssueSeverity.Critical, T0);

        await Registry(db).RaiseAsync(request);

        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).Title.Should().Be(AlertKindCatalog.All[request.Fingerprint.Kind].DisplayName);
    }

    [Fact]
    public async Task A_poll_re_raise_of_the_same_severity_does_not_enqueue()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, sink) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Error, T0);
        await Registry(db).RaiseAsync(request);

        await Registry(db).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(10) });

        (await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync()).Should().ContainSingle().Which.SinkInstanceId.Should().Be(sink);
    }

    [Fact]
    public async Task A_severity_increase_enqueues_and_supersedes_the_lower_pending_row_so_retention_can_purge_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Warning, T0);
        await Registry(db).RaiseAsync(request);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE core.alert_delivery_outbox SET claim_token = gen_random_uuid(), claimed_until_utc = now() + interval '2 minutes'");

        await Registry(db).RaiseAsync(request with { Severity = IssueSeverity.Error, RaisedAtUtc = T0.AddSeconds(1) });

        var rows = await db.AlertDeliveryOutbox.AsNoTracking().OrderBy(r => r.Severity).ToListAsync();
        rows.Select(r => (r.Severity, r.State)).Should().Equal((IssueSeverity.Warning, "Superseded"), (IssueSeverity.Error, "Pending"));
        rows[0].CompletedAtUtc.Should().NotBeNull();
        rows[0].ClaimToken.Should().BeNull();
        rows[1].CompletedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_severity_increase_supersedes_only_the_lower_pending_rows_of_its_own_alert_occurrence_and_selected_sinks()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, sink) = await SeedAsync(db, IssueSeverity.Warning);
        var otherSink = Guid.NewGuid();
        db.SeedPluginInstance(otherSink);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink, otherSink]);
        var request = Issue(instance, "code", IssueSeverity.Warning, T0);
        await Registry(db).RaiseAsync(request);
        await Registry(db).RaiseAsync(HostAlert(IssueSeverity.Warning, T0));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alert_delivery_outbox (alert_id, fingerprint, occurrence, severity, sink_instance_id, title, message, level, state, attempts)
            SELECT alert_id, fingerprint, 2, severity, sink_instance_id, title, message, level, state, 0
            FROM core.alert_delivery_outbox WHERE sink_instance_id = {sink} AND fingerprint = {request.Fingerprint.Hash}
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alert_delivery_outbox (alert_id, fingerprint, occurrence, severity, sink_instance_id, title, message, level, state, attempts)
            SELECT alert_id, fingerprint, occurrence, {(int)IssueSeverity.Critical}, sink_instance_id, title, message, level, state, 0
            FROM core.alert_delivery_outbox WHERE sink_instance_id = {sink} AND fingerprint = {request.Fingerprint.Hash} AND occurrence = 1
            """);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);

        await Registry(db).RaiseAsync(request with { Severity = IssueSeverity.Error, RaisedAtUtc = T0.AddSeconds(1) });

        var rows = await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync();
        var own = rows.Where(r => r.Fingerprint == request.Fingerprint.Hash).ToList();
        own.Single(r => r.Occurrence == 1 && r.Severity == IssueSeverity.Warning && r.SinkInstanceId == sink)
            .State.Should().Be("Superseded", "the lower pending row of a selected sink is stale");
        own.Single(r => r.Occurrence == 1 && r.Severity == IssueSeverity.Warning && r.SinkInstanceId == otherSink)
            .State.Should().Be("Pending", "a sink the raise did not select keeps its row");
        own.Single(r => r.Occurrence == 2).State.Should().Be("Pending", "another occurrence is not this raise's");
        own.Single(r => r.Occurrence == 1 && r.Severity == IssueSeverity.Critical).State.Should().Be("Pending", "only lower severities are stale");
        rows.Where(r => r.Fingerprint != request.Fingerprint.Hash).Should().NotBeEmpty().And.OnlyContain(r => r.State == "Pending", "another alert is untouched");
    }

    [Fact]
    public async Task A_severity_increase_leaves_a_lower_row_that_is_no_longer_pending_as_it_was()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Warning, T0);
        await Registry(db).RaiseAsync(request);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE core.alert_delivery_outbox SET state = 'Sent', completed_at_utc = now() - interval '1 hour'");

        await Registry(db).RaiseAsync(request with { Severity = IssueSeverity.Error, RaisedAtUtc = T0.AddSeconds(1) });

        var sent = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(r => r.Severity == IssueSeverity.Warning);
        sent.State.Should().Be("Sent");
        var untouched = await db.Database.SqlQuery<bool>($"SELECT completed_at_utc < now() - interval '30 minutes' AS \"Value\" FROM core.alert_delivery_outbox WHERE id = {sent.Id}").SingleAsync();
        untouched.Should().BeTrue("a sent row keeps the time it completed");
    }

    [Fact]
    public async Task A_superseded_row_is_purged_with_the_other_completed_rows_once_old_enough()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Warning, T0);
        await Registry(db).RaiseAsync(request);
        await Registry(db).RaiseAsync(request with { Severity = IssueSeverity.Error, RaisedAtUtc = T0.AddSeconds(1) });
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE core.alert_delivery_outbox SET completed_at_utc = now() - interval '8 days' WHERE state = 'Superseded'");

        (await new EfAlertDeliveryOutbox(db).PurgeCompletedAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_raise_below_threshold_does_not_enqueue()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Error);

        await Registry(db).RaiseAsync(Issue(instance, "code", IssueSeverity.Warning, T0));

        (await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task No_sinks_selected_does_not_enqueue()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        await SeedSettingsAsync(db, IssueSeverity.Warning, []);

        await Registry(db).RaiseAsync(Issue(instance, "code", IssueSeverity.Error, T0));

        (await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_selected_sink_does_not_lose_a_plugin_alert_and_the_live_sink_still_gets_its_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var live = Guid.NewGuid();
        var gone = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        db.SeedPluginInstance(live);
        db.SeedPluginInstance(gone);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [live, gone]);
        await db.PluginInstances.Where(x => x.Id == gone).ExecuteDeleteAsync();

        await Registry(db).RaiseAsync(Issue(instance, "probe", IssueSeverity.Error, T0));

        (await db.AlertRows.AsNoTracking().CountAsync()).Should().Be(1);
        (await db.AlertDeliveryOutbox.AsNoTracking().Select(x => x.SinkInstanceId).ToListAsync()).Should().Equal(live);
    }

    [Fact]
    public async Task A_deleted_selected_sink_does_not_fail_a_host_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var gone = Guid.NewGuid();
        db.SeedPluginInstance(gone);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [gone]);
        await db.PluginInstances.Where(x => x.Id == gone).ExecuteDeleteAsync();

        var raise = () => Registry(db).RaiseAsync(HostAlert(IssueSeverity.Warning, T0));

        await raise.Should().NotThrowAsync();
        var alert = await db.AlertRows.AsNoTracking().SingleAsync();
        alert.DeliveredOccurrence.Should().BeNull("no sink received it, so a later raise with a live sink may still deliver this occurrence");
        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Two_contexts_on_one_database_raising_one_fingerprint_enqueue_once_per_sink()
    {
        var database = $"adrace_{Guid.NewGuid():n}";
        await using var seed = await TestDbContextFactory.CreateAsync(database);
        var instance = Guid.NewGuid();
        var sinks = new[] { Guid.NewGuid(), Guid.NewGuid() };
        seed.SeedPluginInstance(instance);
        foreach (var sink in sinks) seed.SeedPluginInstance(sink);
        await SeedSettingsAsync(seed, IssueSeverity.Warning, sinks);
        const int rounds = 10;
        for (var i = 0; i < rounds; i++)
        {
            await using var db1 = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
            await using var db2 = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
            var request = Issue(instance, $"race-{i}", IssueSeverity.Error, T0);
            await Task.WhenAll(
                Task.Run(() => Registry(db1).RaiseAsync(request)),
                Task.Run(() => Registry(db2).RaiseAsync(request with { RaisedAtUtc = T0.AddMilliseconds(1) })));
        }

        (await seed.AlertRows.AsNoTracking().Select(x => x.OccurrenceCount).ToListAsync()).Should().HaveCount(rounds).And.NotBeEmpty().And.OnlyContain(count => count == 1, "a condition alert counts an occurrence on reopen, not on a repeat raise");
        (await seed.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(rounds * sinks.Length);
    }

    [Fact]
    public async Task A_resolved_alert_re_raised_creates_new_occurrence()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Error, T0);
        var registry = Registry(db);
        await registry.RaiseAsync(request);

        await registry.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(5));
        await registry.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(10) });

        var rows = await db.AlertDeliveryOutbox.AsNoTracking().OrderBy(r => r.Occurrence).ToListAsync();
        rows.Select(r => r.Occurrence).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Error_warning_error_delivers_the_error_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Error);
        var request = Issue(instance, "code", IssueSeverity.Error, T0);

        await Registry(db).RaiseAsync(request);
        await Registry(db).RaiseAsync(request with { Severity = IssueSeverity.Warning, RaisedAtUtc = T0.AddSeconds(1) });
        await Registry(db).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(2) });

        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_snooze_that_lifts_does_not_deliver_the_standing_alert_it_held_back()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Error);
        var request = Issue(instance, "code", IssueSeverity.Error, T0);
        var registry = Registry(db);
        await registry.RaiseAsync(request);
        await registry.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(1));
        await registry.SnoozeAsync(request.Fingerprint.Hash, TimeSpan.FromHours(1), null, null, T0.AddSeconds(2));
        await registry.RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(3) });
        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(1, "the second occurrence was raised under a snooze");

        await registry.RunMaintenanceAsync(TimeSpan.FromDays(30), T0.AddHours(2));
        await registry.RaiseAsync(request with { RaisedAtUtc = T0.AddHours(2).AddSeconds(5) });

        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(1, "lifting a snooze is not a new occurrence");
    }

    [Fact]
    public async Task A_new_occurrence_under_a_silence_that_covers_it_is_not_delivered()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (instance, _) = await SeedAsync(db, IssueSeverity.Warning);
        var request = Issue(instance, "code", IssueSeverity.Critical, T0);
        var registry = Registry(db);
        await registry.RaiseAsync(request);
        await registry.SilenceAsync(request.Fingerprint.Hash, null, null, T0.AddSeconds(1));
        await registry.ClearAsync(request.Fingerprint.Hash, T0.AddSeconds(2));

        await registry.RaiseAsync(request with { Severity = IssueSeverity.Error, RaisedAtUtc = T0.AddSeconds(3) });

        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Turning_delivery_on_or_lowering_the_threshold_does_not_deliver_standing_alerts()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        db.SeedPluginInstance(sink);
        var request = Issue(instance, "code", IssueSeverity.Warning, T0);
        await SeedSettingsAsync(db, IssueSeverity.Warning, []);
        await Registry(db).RaiseAsync(request);

        await SeedSettingsAsync(db, IssueSeverity.Error, [sink]);
        await Registry(db).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(10) });
        await SeedSettingsAsync(db, IssueSeverity.Warning, [sink]);
        await Registry(db).RaiseAsync(request with { RaisedAtUtc = T0.AddSeconds(20) });

        (await db.AlertDeliveryOutbox.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_recheck_skips_rows_of_a_deselected_sink_a_suppressed_alert_and_an_alert_that_is_gone_but_not_the_rest()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        var kept = Guid.NewGuid();
        var dropped = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        db.SeedPluginInstance(kept);
        db.SeedPluginInstance(dropped);
        await SeedSettingsAsync(db, IssueSeverity.Warning, [kept, dropped]);
        var plain = Issue(instance, "plain", IssueSeverity.Error, T0);
        var muted = Issue(instance, "muted", IssueSeverity.Error, T0);
        await Registry(db).RaiseAsync(plain);
        await Registry(db).RaiseAsync(muted);
        await Registry(db).SilenceAsync(muted.Fingerprint.Hash, null, null, T0.AddSeconds(1));
        await SeedSettingsAsync(db, IssueSeverity.Warning, [kept]);
        var rows = await db.AlertDeliveryOutbox.AsNoTracking().ToListAsync();
        var orphan = new AlertDeliveryOutboxRow
        {
            Id = 999_999, AlertId = Guid.NewGuid(), Fingerprint = plain.Fingerprint.Hash, Occurrence = 1, Severity = IssueSeverity.Error,
            SinkInstanceId = kept, Title = "t", Message = "m", Level = "error", State = "Pending"
        };

        var skipped = await new EfAlertDeliveryRecheck(db).RowsToSkipAsync([.. rows, orphan], T0.AddSeconds(2), CancellationToken.None);

        var expected = rows.Where(r => r.Fingerprint == muted.Fingerprint.Hash || r.SinkInstanceId == dropped).Select(r => r.Id).Append(orphan.Id);
        skipped.Should().BeEquivalentTo(expected);
        skipped.Should().NotContain(rows.Single(r => r.Fingerprint == plain.Fingerprint.Hash && r.SinkInstanceId == kept).Id);
    }

    private static async Task<(Guid Instance, Guid Sink)> SeedAsync(ReeveDbContext db, IssueSeverity threshold)
    {
        var instance = Guid.NewGuid();
        var sink = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        db.SeedPluginInstance(sink);
        await SeedSettingsAsync(db, threshold, [sink]);
        return (instance, sink);
    }

    private static async Task SeedSettingsAsync(ReeveDbContext db, IssueSeverity severity, IReadOnlyList<Guid> sinkIds)
    {
        var store = new RuntimeSettingsStore(db, new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        await new AlertDeliverySettings(severity, sinkIds).WriteAsync(store);
    }

    private static EfAlertRegistry Registry(ReeveDbContext db) => new(db, Substitute.For<IAlertChangeNotifier>());

    private static AlertRaiseRequest Issue(Guid instance, string code, IssueSeverity severity, DateTimeOffset at) =>
        new(PluginIssueAlerts.FingerprintOf(instance, code), severity,
            new AlertPayload("message", null, null, null, null), at, PluginAuthored: true);

    private static AlertRaiseRequest HostAlert(IssueSeverity severity, DateTimeOffset at)
    {
        var (code, parameters) = severity == IssueSeverity.Critical
            ? ("cluster.safe_mode", new Dictionary<string, string?> { ["replica"] = "outbox-test" })
            : ("cluster.start_refused", new Dictionary<string, string?> { ["replica"] = "outbox-test" });
        return new(AlertFingerprint.Create(AlertKindCatalog.All[code], parameters), severity,
            new AlertPayload("a host alert", null, null, null, null), at);
    }
}

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertDeliveryOutboxStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Concurrent_claimers_get_disjoint_rows()
    {
        const string database = "alert_delivery_disjoint";
        await using var seed = await TestDbContextFactory.CreateAsync(database);
        var rows = await SeedRowsAsync(seed, 2, oneSink: true);
        await using var db1 = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        await using var db2 = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);

        var results = await Task.WhenAll(
            ClaimAsync(db1, 1),
            ClaimAsync(db2, 1));

        results[0].Should().ContainSingle();
        results[1].Should().ContainSingle();
        results[0][0].Id.Should().NotBe(results[1][0].Id);
        results.SelectMany(x => x).Select(x => x.Id).Should().BeEquivalentTo(rows.Select(x => x.Id));
    }

    [Fact]
    public async Task A_long_queue_of_one_sink_leaves_every_other_sink_its_share_of_a_claim()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var queued = await SeedRowsAsync(db, 25, oneSink: true);
        var other = Guid.NewGuid();
        db.SeedPluginInstance(other);
        db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
        {
            AlertId = queued[0].AlertId, Fingerprint = queued[0].Fingerprint, Occurrence = 1, Severity = IssueSeverity.Critical,
            SinkInstanceId = other, Title = "title", Message = "message", Level = "critical", State = "Pending",
        });
        await db.SaveChangesAsync();

        var claimed = await ClaimAsync(db);

        claimed.Should().HaveCount(21);
        claimed.Where(row => row.SinkInstanceId != other).Select(row => row.Id).Should().BeEquivalentTo(queued.Take(20).Select(row => row.Id));
        (await ClaimAsync(db, busy: [queued[0].SinkInstanceId])).Should().BeEmpty("the sink is still busy with its last rows");
        (await ClaimAsync(db)).Should().HaveCount(5);
    }

    [Fact]
    public async Task Claimed_row_is_not_reclaimed_until_its_claim_expires()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);

        (await ClaimAsync(db)).Should().ContainSingle();
        (await ClaimAsync(db)).Should().BeEmpty();
        await db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET claimed_until_utc = now() - interval '1 second' WHERE id = {rows[0].Id}");

        (await ClaimAsync(db)).Should().ContainSingle();
    }

    [Fact]
    public async Task Stale_token_outcome_does_not_change_a_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();

        (await store.MarkSentAsync(claimed.Id, Guid.NewGuid())).Should().BeFalse();
        var current = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(x => x.Id == rows[0].Id);
        (current.State, current.ClaimToken, current.CompletedAtUtc).Should().Be(("Pending", claimed.ClaimToken, null));
    }

    [Theory]
    [InlineData("Sent")]
    [InlineData("Failed")]
    [InlineData("Skipped")]
    public async Task An_outcome_completes_a_claimed_row_once_on_the_database_clock_and_frees_it(string outcome)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();
        var token = claimed.ClaimToken!.Value;
        await using var frozen = await db.Database.BeginTransactionAsync();
        var transactionNow = await FrozenNowAsync(db);

        var done = outcome switch
        {
            "Sent" => await store.MarkSentAsync(claimed.Id, token),
            "Failed" => await store.MarkFailedAsync(claimed.Id, token, "InvalidOperationException: sink refused"),
            _ => await store.MarkSkippedAsync(claimed.Id, token),
        };

        done.Should().BeTrue();
        var row = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(x => x.Id == rows[0].Id);
        await frozen.CommitAsync();
        row.State.Should().Be(outcome);
        row.CompletedAtUtc.Should().Be(transactionNow, "the completion time is the database's now(), not a client clock read");
        (row.ClaimToken, row.ClaimedUntilUtc).Should().Be(((Guid?)null, (DateTimeOffset?)null));
        row.LastError.Should().Be(outcome == "Failed" ? "InvalidOperationException: sink refused" : null);

        (await store.MarkSentAsync(claimed.Id, token)).Should().BeFalse("the claim was released with the outcome");
        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(x => x.Id == rows[0].Id)).State.Should().Be(outcome);
    }

    [Fact]
    public async Task A_reschedule_returns_the_row_to_the_queue_after_its_backoff_on_the_database_clock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();
        var token = claimed.ClaimToken!.Value;
        var backoff = TimeSpan.FromMinutes(2);
        var reason = new HttpRequestException("down");
        await using var frozen = await db.Database.BeginTransactionAsync();
        var transactionNow = await FrozenNowAsync(db);

        (await store.RescheduleAsync(claimed.Id, Guid.NewGuid(), backoff, reason)).Should().BeFalse("a stale token reschedules nothing");
        (await store.RescheduleAsync(claimed.Id, token, backoff, reason)).Should().BeTrue();

        var row = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(x => x.Id == rows[0].Id);
        await frozen.CommitAsync();
        (row.State, row.ClaimToken, row.ClaimedUntilUtc, row.CompletedAtUtc).Should().Be(("Pending", (Guid?)null, (DateTimeOffset?)null, (DateTimeOffset?)null));
        row.LastError.Should().Be("HttpRequestException: down");
        row.NextAttemptAtUtc.Should().Be(transactionNow + backoff, "the back-off counts from the database's now(), not a client clock read");
        (await ClaimAsync(db)).Should().BeEmpty("the row is not due until its backoff has passed");
        await db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET next_attempt_at_utc = now() WHERE id = {rows[0].Id}");
        (await ClaimAsync(db)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_row_that_is_no_longer_pending_is_not_rescheduled()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET state = 'Superseded' WHERE id = {rows[0].Id}"));

        (await store.RescheduleAsync(claimed.Id, claimed.ClaimToken!.Value, TimeSpan.FromSeconds(30), new TimeoutException())).Should().BeFalse();
        (await store.MarkSentAsync(claimed.Id, claimed.ClaimToken!.Value)).Should().BeFalse();
        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync(x => x.Id == rows[0].Id)).State.Should().Be("Superseded");
    }

    [Fact]
    public async Task A_claim_spends_no_attempt_and_each_begun_attempt_spends_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();

        claimed.Attempts.Should().Be(0);
        (await store.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value)).Should().Be(1);
        (await store.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value)).Should().Be(2);
    }

    [Fact]
    public async Task Beginning_an_attempt_extends_the_claim()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();
        await db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET claimed_until_utc = now() + interval '1 second' WHERE id = {rows[0].Id}");

        await store.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value);

        var stillClaimed = await db.Database.SqlQuery<bool>($"SELECT claimed_until_utc > now() + interval '1 minute' AS \"Value\" FROM core.alert_delivery_outbox WHERE id = {rows[0].Id}").SingleAsync();
        stillClaimed.Should().BeTrue();
        (await ClaimAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_attempt_cannot_begin_on_a_lost_claim_or_a_row_that_is_no_longer_pending()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 1);
        var store = new EfAlertDeliveryOutbox(db);
        var claimed = (await ClaimAsync(db)).Single();

        (await store.BeginAttemptAsync(claimed.Id, Guid.NewGuid())).Should().BeNull();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET state = 'Superseded' WHERE id = {rows[0].Id}"));
        (await store.BeginAttemptAsync(claimed.Id, claimed.ClaimToken!.Value)).Should().BeNull();
    }

    [Fact]
    public async Task Purge_removes_only_completed_rows_older_than_seven_days()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 3);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET state = 'Sent', completed_at_utc = now() - interval '8 days' WHERE id = {rows[0].Id}"));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET state = 'Failed', completed_at_utc = now() - interval '6 days' WHERE id = {rows[1].Id}"));

        (await new EfAlertDeliveryOutbox(db).PurgeAsync()).Should().Be(1);
        var remaining = await db.AlertDeliveryOutbox.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        remaining.Select(x => x.Id).Should().Equal(rows[1].Id, rows[2].Id);
    }

    [Fact]
    public async Task A_replica_leaves_the_rows_of_a_sink_it_does_not_run_to_the_others_until_they_expire_or_the_sink_is_disabled()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var rows = await SeedRowsAsync(db, 3);
        var elsewhere = new EfAlertDeliveryOutbox(db);

        (await elsewhere.ClaimAsync([], [])).Should().BeEmpty();
        await db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET expires_at_utc = now() WHERE id = {rows[0].Id}");
        await db.PluginInstances.Where(instance => instance.Id == rows[1].SinkInstanceId)
            .ExecuteUpdateAsync(set => set.SetProperty(instance => instance.IsEnabled, false));

        (await elsewhere.ClaimAsync([], [])).Select(row => row.Id).Should().BeEquivalentTo([rows[0].Id, rows[1].Id]);
        (await ClaimAsync(db)).Select(row => row.Id).Should().Equal(rows[2].Id);
    }

    private static async Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(ReeveDbContext db, int maxPerSink = 20, params Guid[] busy) =>
        await new EfAlertDeliveryOutbox(db).ClaimAsync(
            await db.PluginInstances.Select(instance => instance.Id).ToListAsync(), busy, maxPerSink);

    private static async Task<DateTimeOffset> FrozenNowAsync(ReeveDbContext db)
    {
        var now = (await db.Database.SqlQuery<DateTimeOffset>($"SELECT now() AS \"Value\"").ToListAsync())[0];
        await db.Database.ExecuteSqlAsync($"SELECT pg_sleep(0.1)");
        return now;
    }

    private static async Task<List<AlertDeliveryOutboxRow>> SeedRowsAsync(ReeveDbContext db, int count, bool oneSink = false)
    {
        var shared = Guid.NewGuid();
        var instanceIds = Enumerable.Range(0, count).Select(_ => oneSink ? shared : Guid.NewGuid()).ToArray();
        foreach (var instanceId in instanceIds) db.SeedPluginInstance(instanceId);
        var request = new AlertRaiseRequest(
            AlertFingerprint.Create(AlertKindCatalog.All["configuration.invalid"], new Dictionary<string, string?> { ["feature"] = "egress", ["replica"] = "outbox-test" }),
            IssueSeverity.Error, new AlertPayload("outbox test", null, null, null, null), T0);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        await registry.RaiseAsync(request);
        var alertId = await db.AlertRows.Where(x => x.Fingerprint == request.Fingerprint.Hash).Select(x => x.Id).SingleAsync();
        var rows = instanceIds.Select((instanceId, index) => new AlertDeliveryOutboxRow
        {
            AlertId = alertId,
            Fingerprint = request.Fingerprint.Hash,
            Occurrence = index + 1,
            Severity = IssueSeverity.Error,
            SinkInstanceId = instanceId,
            Title = $"title-{index}",
            Message = "message",
            Level = "critical",
            State = "Pending",
            Attempts = 0,
            NextAttemptAtUtc = T0,
            CreatedAtUtc = T0
        }).ToList();
        db.AlertDeliveryOutbox.AddRange(rows);
        await db.SaveChangesAsync();
        return rows;
    }
}

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelJobStoreCasTests
{
    public enum Miss { OtherWorker, ExpiredLease, NotRunning, UnknownId }

    private static EfDeviceModelJobStore Store(ReeveDbContext db) => new(db, new DeviceModelJobSignal(), TimeProvider.System);

    private static async Task<Guid> SeedAsync(ReeveDbContext db, string state = DeviceModelJobStates.Running,
        string kind = DeviceModelJobKinds.Collapse, string? claimedBy = "w", double? leaseSeconds = 600, int attempts = 1,
        string? reason = null, double? deadlineSeconds = null, double? nextAttemptSeconds = null, Guid? modelEventId = null,
        double updatedAgoSeconds = 0)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs
                (id, kind, source_id, device_id, options, state, attempts, result_reason, claimed_by, lease_until, deadline,
                 model_event_id, created_at, updated_at, next_attempt_at)
            VALUES ({id}, {kind}, {Guid.NewGuid()}, {Guid.NewGuid()}, jsonb_build_object(), {state}, {attempts}, {reason}, {claimedBy},
                now() + {leaseSeconds} * interval '1 second', now() + {deadlineSeconds} * interval '1 second',
                {modelEventId}, now() - {updatedAgoSeconds} * interval '1 second', now() - {updatedAgoSeconds} * interval '1 second',
                now() + {nextAttemptSeconds} * interval '1 second')
            """);
        return id;
    }

    private static Task<DeviceModelJob> ReadAsync(ReeveDbContext db, Guid id)
        => db.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.Id == id);

    private static async Task<(Guid Seeded, Guid Call, string Worker)> ArrangeAsync(ReeveDbContext db, Miss miss,
        string kind = DeviceModelJobKinds.Collapse)
    {
        var seeded = await SeedAsync(db, state: miss == Miss.NotRunning ? DeviceModelJobStates.Queued : DeviceModelJobStates.Running,
            kind: kind, leaseSeconds: miss == Miss.ExpiredLease ? -5 : 600);
        return (seeded, miss == Miss.UnknownId ? Guid.NewGuid() : seeded, miss == Miss.OtherWorker ? "intruder" : "w");
    }

    [Fact]
    public async Task Renew_extends_a_held_lease()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, leaseSeconds: 600);
        var before = await ReadAsync(db, id);

        (await Store(db).RenewLeaseAsync(id, "w", TimeSpan.FromSeconds(60), CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.LeaseUntilUtc.Should().BeBefore(before.LeaseUntilUtc!.Value);
        (after.LeaseUntilUtc!.Value - after.UpdatedAtUtc).Should().Be(TimeSpan.FromSeconds(60));
        after.State.Should().Be(DeviceModelJobStates.Running);
        after.ClaimedBy.Should().Be("w");
    }

    [Theory]
    [InlineData(Miss.OtherWorker)]
    [InlineData(Miss.ExpiredLease)]
    [InlineData(Miss.NotRunning)]
    [InlineData(Miss.UnknownId)]
    public async Task Renew_of_a_row_the_caller_does_not_hold_changes_nothing(Miss miss)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call, worker) = await ArrangeAsync(db, miss);
        var before = await ReadAsync(db, seeded);

        (await Store(db).RenewLeaseAsync(call, worker, TimeSpan.FromHours(1), CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Complete_without_an_event_finishes_a_held_row_and_keeps_its_event()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var eventId = Guid.NewGuid();
        var id = await SeedAsync(db, modelEventId: eventId);

        (await Store(db).TryCompleteAsync(id, "w", DeviceModelJobStates.Done, "why", null, CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Done);
        after.ResultReason.Should().Be("why");
        after.ModelEventId.Should().Be(eventId);
        after.ClaimedBy.Should().BeNull();
        after.LeaseUntilUtc.Should().BeNull();
    }

    [Fact]
    public async Task Complete_with_an_event_records_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db);
        var eventId = Guid.NewGuid();

        (await Store(db).TryCompleteAsync(id, "w", DeviceModelJobStates.Applied, null, eventId, CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Applied);
        after.ModelEventId.Should().Be(eventId);
        after.ClaimedBy.Should().BeNull();
    }

    [Theory]
    [InlineData(Miss.OtherWorker, false)]
    [InlineData(Miss.ExpiredLease, false)]
    [InlineData(Miss.NotRunning, false)]
    [InlineData(Miss.UnknownId, false)]
    [InlineData(Miss.OtherWorker, true)]
    [InlineData(Miss.ExpiredLease, true)]
    [InlineData(Miss.NotRunning, true)]
    [InlineData(Miss.UnknownId, true)]
    public async Task Complete_of_a_row_the_caller_does_not_hold_changes_nothing(Miss miss, bool withEvent)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call, worker) = await ArrangeAsync(db, miss);
        var before = await ReadAsync(db, seeded);

        (await Store(db).TryCompleteAsync(call, worker, DeviceModelJobStates.Done, "late", withEvent ? Guid.NewGuid() : null,
            CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Retry_reason_is_set_on_a_held_redescribe_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe);

        (await Store(db).SetRedescribeRetryReasonAsync(id, "w", "relay", CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.ResultReason.Should().Be("relay");
        after.State.Should().Be(DeviceModelJobStates.Running);
        after.ClaimedBy.Should().Be("w");
    }

    [Theory]
    [InlineData(Miss.OtherWorker)]
    [InlineData(Miss.ExpiredLease)]
    [InlineData(Miss.NotRunning)]
    [InlineData(Miss.UnknownId)]
    public async Task Retry_reason_of_a_row_the_caller_does_not_hold_changes_nothing(Miss miss)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call, worker) = await ArrangeAsync(db, miss, DeviceModelJobKinds.Redescribe);
        var before = await ReadAsync(db, seeded);

        (await Store(db).SetRedescribeRetryReasonAsync(call, worker, "relay", CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Retry_reason_is_refused_for_a_held_row_of_another_kind()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, kind: DeviceModelJobKinds.Collapse);
        var before = await ReadAsync(db, id);

        (await Store(db).SetRedescribeRetryReasonAsync(id, "w", "relay", CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, id)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Queued)]
    [InlineData(DeviceModelJobStates.Running)]
    public async Task Redescribe_completion_finishes_an_open_redescribe_whoever_holds_it(string openState)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, state: openState, kind: DeviceModelJobKinds.Redescribe, claimedBy: "someone", leaseSeconds: -5);
        var eventId = Guid.NewGuid();

        (await Store(db).TryCompleteRedescribeAsync(id, DeviceModelJobStates.Failed, "no-owner", eventId, CancellationToken.None))
            .Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Failed);
        after.ResultReason.Should().Be("no-owner");
        after.ModelEventId.Should().Be(eventId);
        after.ClaimedBy.Should().BeNull();
        after.LeaseUntilUtc.Should().BeNull();
    }

    [Theory]
    [InlineData("terminal", DeviceModelJobStates.Done, DeviceModelJobKinds.Redescribe)]
    [InlineData("other-kind", DeviceModelJobStates.Running, DeviceModelJobKinds.Collapse)]
    [InlineData("unknown-id", DeviceModelJobStates.Running, DeviceModelJobKinds.Redescribe)]
    public async Task Redescribe_completion_changes_nothing_for_a_closed_row_another_kind_or_an_unknown_id(string miss, string state, string kind)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, state: state, kind: kind);
        var before = await ReadAsync(db, id);

        (await Store(db).TryCompleteRedescribeAsync(miss == "unknown-id" ? Guid.NewGuid() : id, DeviceModelJobStates.Failed, "x", null,
            CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, id)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Release_expires_the_lease_of_a_claim_even_when_it_has_already_lapsed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, leaseSeconds: -30);

        (await Store(db).ReleaseClaimAsync(id, "w", CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.ClaimedBy.Should().BeNull();
        after.State.Should().Be(DeviceModelJobStates.Running);
        after.LeaseUntilUtc.Should().Be(after.UpdatedAtUtc);
    }

    [Theory]
    [InlineData(Miss.OtherWorker)]
    [InlineData(Miss.NotRunning)]
    [InlineData(Miss.UnknownId)]
    public async Task Release_of_a_row_the_caller_does_not_hold_changes_nothing(Miss miss)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call, worker) = await ArrangeAsync(db, miss);
        var before = await ReadAsync(db, seeded);

        (await Store(db).ReleaseClaimAsync(call, worker, CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Startup_recovery_in_one_process_frees_its_own_live_claims_and_every_lapsed_one_but_nothing_else()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var mine = await SeedAsync(db, claimedBy: "host:1");
        var lapsed = await SeedAsync(db, claimedBy: "other:1", leaseSeconds: -5);
        var theirs = await SeedAsync(db, claimedBy: "other:2");
        var queued = await SeedAsync(db, state: DeviceModelJobStates.Queued, claimedBy: "host:3");
        var done = await SeedAsync(db, state: DeviceModelJobStates.Done, claimedBy: "host:4");
        var queuedBefore = await ReadAsync(db, queued);
        var doneBefore = await ReadAsync(db, done);
        var theirsBefore = await ReadAsync(db, theirs);

        (await Store(db).RecoverOnStartupAsync("host:", false, CancellationToken.None)).Should().Be(2);

        (await ReadAsync(db, mine)).ClaimedBy.Should().BeNull();
        (await ReadAsync(db, lapsed)).ClaimedBy.Should().BeNull();
        (await ReadAsync(db, theirs)).Should().BeEquivalentTo(theirsBefore);
        (await ReadAsync(db, queued)).Should().BeEquivalentTo(queuedBefore);
        (await ReadAsync(db, done)).Should().BeEquivalentTo(doneBefore);
    }

    [Fact]
    public async Task Startup_recovery_in_a_cluster_frees_only_lapsed_claims_even_of_its_own_prefix()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var liveOwn = await SeedAsync(db, claimedBy: "host:1");
        var lapsedOwn = await SeedAsync(db, claimedBy: "host:2", leaseSeconds: -5);
        var liveOwnBefore = await ReadAsync(db, liveOwn);

        (await Store(db).RecoverOnStartupAsync("host:", true, CancellationToken.None)).Should().Be(1);

        (await ReadAsync(db, liveOwn)).Should().BeEquivalentTo(liveOwnBefore);
        (await ReadAsync(db, lapsedOwn)).ClaimedBy.Should().BeNull();
    }

    [Theory]
    [InlineData("ho_t:")]
    [InlineData("%")]
    public async Task Startup_recovery_reads_the_worker_prefix_as_text_not_as_a_pattern(string prefix)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, claimedBy: "host:1");
        var before = await ReadAsync(db, id);

        (await Store(db).RecoverOnStartupAsync(prefix, false, CancellationToken.None)).Should().Be(0);

        (await ReadAsync(db, id)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Startup_recovery_matches_a_prefix_that_ends_in_a_backslash_literally()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, claimedBy: "host:\\1");

        (await Store(db).RecoverOnStartupAsync("host:\\", false, CancellationToken.None)).Should().Be(1);

        (await ReadAsync(db, id)).ClaimedBy.Should().BeNull();
    }

    [Fact]
    public async Task Startup_recovery_matches_a_prefix_that_contains_pattern_characters_literally()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, claimedBy: "ho_t%:1");

        (await Store(db).RecoverOnStartupAsync("ho_t%:", false, CancellationToken.None)).Should().Be(1);

        (await ReadAsync(db, id)).ClaimedBy.Should().BeNull();
    }

    [Fact]
    public async Task Deadline_sweep_fails_only_open_redescribes_and_clears_a_running_claim()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var running = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe, reason: "timeout", deadlineSeconds: -5);
        var otherKind = await SeedAsync(db, kind: DeviceModelJobKinds.Collapse, reason: "timeout", deadlineSeconds: -5);
        var closed = await SeedAsync(db, state: DeviceModelJobStates.Done, kind: DeviceModelJobKinds.Redescribe, claimedBy: null,
            leaseSeconds: null, reason: "timeout", deadlineSeconds: -5);
        var notDue = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe, reason: "timeout", deadlineSeconds: 300);
        var noReason = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe, deadlineSeconds: -5);
        var neverTried = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, claimedBy: null,
            leaseSeconds: null, attempts: 0, reason: "timeout", deadlineSeconds: -5);
        var otherKindBefore = await ReadAsync(db, otherKind);
        var closedBefore = await ReadAsync(db, closed);
        var queued = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, claimedBy: null,
            leaseSeconds: null, reason: "relay", deadlineSeconds: -5);
        var kept = new[] { notDue, noReason, neverTried };
        var keptBefore = new List<DeviceModelJob>();
        foreach (var id in kept) keptBefore.Add(await ReadAsync(db, id));

        (await Store(db).FailExpiredRedescribeAsync(CancellationToken.None)).Should().Be(2);

        (await ReadAsync(db, queued)).State.Should().Be(DeviceModelJobStates.Failed);
        var failed = await ReadAsync(db, running);
        failed.State.Should().Be(DeviceModelJobStates.Failed);
        failed.ResultReason.Should().Be("timeout");
        failed.ClaimedBy.Should().BeNull();
        failed.LeaseUntilUtc.Should().BeNull();
        (await ReadAsync(db, otherKind)).Should().BeEquivalentTo(otherKindBefore);
        (await ReadAsync(db, closed)).Should().BeEquivalentTo(closedBefore);
        for (var i = 0; i < kept.Length; i++) (await ReadAsync(db, kept[i])).Should().BeEquivalentTo(keptBefore[i]);
    }

    [Fact]
    public async Task Next_wake_of_an_empty_queue_is_none_and_terminal_rows_do_not_count()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Store(db);
        (await store.GetNextWakeDelayAsync(CancellationToken.None)).Should().BeNull();

        await SeedAsync(db, state: DeviceModelJobStates.Done, claimedBy: null, leaseSeconds: -100, nextAttemptSeconds: -100);

        (await store.GetNextWakeDelayAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Next_wake_is_the_earliest_of_the_open_rows_and_never_under_a_second()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Store(db);
        await SeedAsync(db, leaseSeconds: 300);
        await SeedAsync(db, state: DeviceModelJobStates.Queued, claimedBy: null, leaseSeconds: null, attempts: 0, nextAttemptSeconds: 120);

        var delay = await store.GetNextWakeDelayAsync(CancellationToken.None);

        delay.Should().BeGreaterThan(TimeSpan.FromSeconds(100)).And.BeLessThan(TimeSpan.FromSeconds(125));

        await SeedAsync(db, state: DeviceModelJobStates.Queued, claimedBy: null, leaseSeconds: null, attempts: 0, nextAttemptSeconds: null);

        (await store.GetNextWakeDelayAsync(CancellationToken.None)).Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Next_wake_of_a_queued_redescribe_is_its_deadline_when_that_comes_before_the_retry()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, claimedBy: null, leaseSeconds: null,
            reason: "relay", deadlineSeconds: 60, nextAttemptSeconds: 3600);

        var delay = await Store(db).GetNextWakeDelayAsync(CancellationToken.None);

        delay.Should().BeGreaterThan(TimeSpan.FromSeconds(40)).And.BeLessThan(TimeSpan.FromSeconds(65));
    }

    [Fact]
    public async Task Next_wake_of_a_running_redescribe_is_its_deadline_when_that_comes_before_the_lease_ends()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe, reason: "relay", leaseSeconds: 300, deadlineSeconds: 60);

        var delay = await Store(db).GetNextWakeDelayAsync(CancellationToken.None);

        delay.Should().BeGreaterThan(TimeSpan.FromSeconds(40)).And.BeLessThan(TimeSpan.FromSeconds(65));
    }

    [Fact]
    public async Task Retention_takes_the_oldest_five_hundred_terminal_jobs_and_events_per_pass()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs (id, kind, source_id, device_id, options, state, attempts, created_at, updated_at)
            SELECT gen_random_uuid(), 'collapse', gen_random_uuid(), gen_random_uuid(), jsonb_build_object(),
                   (ARRAY['done','applied','unchanged','failed'])[1 + g % 4], 1, now(), now() - interval '40 days' + g * interval '1 second'
            FROM generate_series(1, 502) g
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_events (id, device_id, source_id, origin, classification, deltas, created_at)
            SELECT gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'test', 'structural', '[]'::jsonb,
                   now() - interval '40 days' + g * interval '1 second'
            FROM generate_series(1, 502) g
            """);
        var store = Store(db);
        var newestJobs = await db.DeviceModelJobs.AsNoTracking().OrderByDescending(j => j.UpdatedAtUtc).Take(2).Select(j => j.Id).ToListAsync();
        var newestEvents = await db.DeviceModelEvents.AsNoTracking().OrderByDescending(e => e.CreatedAtUtc).Take(2).Select(e => e.Id).ToListAsync();

        (await store.DeleteExpiredAsync(TimeSpan.FromDays(30), CancellationToken.None)).Should().Be(1000);

        (await db.DeviceModelJobs.AsNoTracking().Select(j => j.Id).ToListAsync()).Should().BeEquivalentTo(newestJobs);
        (await db.DeviceModelEvents.AsNoTracking().Select(e => e.Id).ToListAsync()).Should().BeEquivalentTo(newestEvents);
        (await store.DeleteExpiredAsync(TimeSpan.FromDays(30), CancellationToken.None)).Should().Be(4);
        (await db.DeviceModelJobs.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Retention_keeps_recent_rows_open_jobs_of_every_age_and_events_with_a_running_job()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var recent = await SeedAsync(db, state: DeviceModelJobStates.Done, claimedBy: null, leaseSeconds: null, updatedAgoSeconds: 10 * 86400);
        var oldRunning = await SeedAsync(db, updatedAgoSeconds: 40 * 86400);
        var oldQueued = await SeedAsync(db, state: DeviceModelJobStates.Queued, claimedBy: null, leaseSeconds: null, updatedAgoSeconds: 40 * 86400);
        var heldEvent = Guid.NewGuid();
        var recentEvent = Guid.NewGuid();
        await SeedAsync(db, modelEventId: heldEvent, updatedAgoSeconds: 1);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_events (id, device_id, source_id, origin, classification, deltas, created_at)
            VALUES ({heldEvent}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'test', 'structural', '[]'::jsonb, now() - interval '40 days'),
                   ({recentEvent}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'test', 'structural', '[]'::jsonb, now() - interval '10 days')
            """);

        (await Store(db).DeleteExpiredAsync(TimeSpan.FromDays(30), CancellationToken.None)).Should().Be(0);

        (await db.DeviceModelJobs.AsNoTracking().Select(j => j.Id).ToListAsync()).Should().Contain([recent, oldRunning, oldQueued]);
        (await db.DeviceModelEvents.AsNoTracking().Select(e => e.Id).ToListAsync()).Should().BeEquivalentTo([heldEvent, recentEvent]);
    }
}

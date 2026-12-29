using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelJobStoreCasTests
{
    public enum Miss { NotRunning, UnknownId }

    private static EfDeviceModelJobStore Store(ReeveDbContext db) => new(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);

    private static async Task<Guid> SeedAsync(ReeveDbContext db, string state = DeviceModelJobStates.Running,
        string kind = DeviceModelJobKinds.Collapse, int attempts = 1, string? reason = null, double? deadlineSeconds = null,
        Guid? modelEventId = null, double updatedAgoSeconds = 0)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs
                (id, kind, source_id, device_id, options, state, attempts, result_reason, deadline, model_event_id, created_at, updated_at)
            VALUES ({id}, {kind}, {Guid.NewGuid()}, {Guid.NewGuid()}, jsonb_build_object(), {state}, {attempts}, {reason},
                now() + {deadlineSeconds} * interval '1 second', {modelEventId},
                now() - {updatedAgoSeconds} * interval '1 second', now() - {updatedAgoSeconds} * interval '1 second')
            """);
        return id;
    }

    private static Task<DeviceModelJob> ReadAsync(ReeveDbContext db, Guid id)
        => db.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.Id == id);

    private static async Task<(Guid Seeded, Guid Call)> ArrangeAsync(ReeveDbContext db, Miss miss,
        string kind = DeviceModelJobKinds.Collapse)
    {
        var seeded = await SeedAsync(db, state: miss == Miss.NotRunning ? DeviceModelJobStates.Queued : DeviceModelJobStates.Running, kind: kind);
        return (seeded, miss == Miss.UnknownId ? Guid.NewGuid() : seeded);
    }

    [Fact]
    public async Task Complete_without_an_event_finishes_a_running_row_and_keeps_its_event()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var eventId = Guid.NewGuid();
        var id = await SeedAsync(db, modelEventId: eventId);

        (await Store(db).TryCompleteAsync(id, 1, DeviceModelJobStates.Done, "why", null, CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Done);
        after.ResultReason.Should().Be("why");
        after.ModelEventId.Should().Be(eventId);
    }

    [Fact]
    public async Task Complete_with_an_event_records_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db);
        var eventId = Guid.NewGuid();

        (await Store(db).TryCompleteAsync(id, 1, DeviceModelJobStates.Applied, null, eventId, CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Applied);
        after.ModelEventId.Should().Be(eventId);
    }

    [Theory]
    [InlineData(Miss.NotRunning, false)]
    [InlineData(Miss.UnknownId, false)]
    [InlineData(Miss.NotRunning, true)]
    [InlineData(Miss.UnknownId, true)]
    public async Task Complete_of_a_row_that_is_not_running_changes_nothing(Miss miss, bool withEvent)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call) = await ArrangeAsync(db, miss);
        var before = await ReadAsync(db, seeded);

        (await Store(db).TryCompleteAsync(call, 1, DeviceModelJobStates.Done, "late", withEvent ? Guid.NewGuid() : null,
            CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Retry_reason_is_set_on_a_running_redescribe()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe);

        (await Store(db).SetRedescribeRetryReasonAsync(id, 1, "relay", CancellationToken.None)).Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.ResultReason.Should().Be("relay");
        after.State.Should().Be(DeviceModelJobStates.Running);
    }

    [Theory]
    [InlineData(Miss.NotRunning)]
    [InlineData(Miss.UnknownId)]
    public async Task Retry_reason_of_a_row_that_is_not_running_changes_nothing(Miss miss)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (seeded, call) = await ArrangeAsync(db, miss, DeviceModelJobKinds.Redescribe);
        var before = await ReadAsync(db, seeded);

        (await Store(db).SetRedescribeRetryReasonAsync(call, 1, "relay", CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, seeded)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Retry_reason_is_refused_for_a_running_row_of_another_kind()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, kind: DeviceModelJobKinds.Collapse);
        var before = await ReadAsync(db, id);

        (await Store(db).SetRedescribeRetryReasonAsync(id, 1, "relay", CancellationToken.None)).Should().BeFalse();

        (await ReadAsync(db, id)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Queued)]
    [InlineData(DeviceModelJobStates.Running)]
    public async Task Redescribe_completion_finishes_an_open_redescribe(string openState)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var id = await SeedAsync(db, state: openState, kind: DeviceModelJobKinds.Redescribe);
        var eventId = Guid.NewGuid();

        (await Store(db).TryCompleteRedescribeAsync(id, DeviceModelJobStates.Failed, "no-owner", eventId, CancellationToken.None))
            .Should().BeTrue();

        var after = await ReadAsync(db, id);
        after.State.Should().Be(DeviceModelJobStates.Failed);
        after.ResultReason.Should().Be("no-owner");
        after.ModelEventId.Should().Be(eventId);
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
    public async Task Deadline_sweep_fails_only_queued_redescribes_with_a_reason_after_an_attempt()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var running = await SeedAsync(db, kind: DeviceModelJobKinds.Redescribe, reason: "timeout", deadlineSeconds: -5);
        var otherKind = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Collapse, reason: "timeout", deadlineSeconds: -5);
        var closed = await SeedAsync(db, state: DeviceModelJobStates.Done, kind: DeviceModelJobKinds.Redescribe, reason: "timeout", deadlineSeconds: -5);
        var notDue = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, reason: "timeout", deadlineSeconds: 300);
        var noReason = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, deadlineSeconds: -5);
        var neverTried = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, attempts: 0, reason: "timeout", deadlineSeconds: -5);
        var otherKindBefore = await ReadAsync(db, otherKind);
        var closedBefore = await ReadAsync(db, closed);
        var queued = await SeedAsync(db, state: DeviceModelJobStates.Queued, kind: DeviceModelJobKinds.Redescribe, reason: "relay", deadlineSeconds: -5);
        var kept = new[] { running, notDue, noReason, neverTried };
        var keptBefore = new List<DeviceModelJob>();
        foreach (var id in kept) keptBefore.Add(await ReadAsync(db, id));

        (await Store(db).FailExpiredRedescribeAsync(CancellationToken.None)).Should().Be(1);

        var failed = await ReadAsync(db, queued);
        failed.State.Should().Be(DeviceModelJobStates.Failed);
        failed.ResultReason.Should().Be("relay");
        (await ReadAsync(db, otherKind)).Should().BeEquivalentTo(otherKindBefore);
        (await ReadAsync(db, closed)).Should().BeEquivalentTo(closedBefore);
        for (var i = 0; i < kept.Length; i++) (await ReadAsync(db, kept[i])).Should().BeEquivalentTo(keptBefore[i]);
    }

    [Fact]
    public async Task A_queued_job_without_a_time_is_due_at_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await SeedAsync(db, state: DeviceModelJobStates.Queued);

        (await Store(db).NextAttemptInAsync([DeviceModelJobKinds.Collapse], CancellationToken.None)).Should().Be(TimeSpan.Zero);
        (await Store(db).NextAttemptInAsync([DeviceModelJobKinds.Redescribe], CancellationToken.None)).Should().BeNull();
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
        var recent = await SeedAsync(db, state: DeviceModelJobStates.Done, updatedAgoSeconds: 10 * 86400);
        var oldRunning = await SeedAsync(db, updatedAgoSeconds: 40 * 86400);
        var oldQueued = await SeedAsync(db, state: DeviceModelJobStates.Queued, updatedAgoSeconds: 40 * 86400);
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

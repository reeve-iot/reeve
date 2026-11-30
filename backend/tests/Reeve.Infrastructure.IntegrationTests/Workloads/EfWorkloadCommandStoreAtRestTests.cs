using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class EfWorkloadCommandStoreAtRestTests
{
    private const string Secret = "0e0800000000000100003000";
    private static readonly DateTimeOffset Now = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = Guid.NewGuid();

    private static EfWorkloadCommandStore NewStore(ReeveDbContext db)
        => new(db, TestDbContextFactory.DataProtectionProvider, NullLogger<EfWorkloadCommandStore>.Instance);

    private static WorkloadCommand NewRow(string? payload = null, DateTimeOffset? createdAt = null)
        => WorkloadCommand.Create(
            Guid.NewGuid(), Instance, "matter.thread.set-network", Guid.NewGuid(), payload ?? $"{{\"dataset\":\"{Secret}\"}}", createdAt ?? Now);

    private sealed record RawColumns(string? Payload, string? Response);

    private static async Task<RawColumns> RawAsync(ReeveDbContext db, Guid id)
        => (await db.Database
            .SqlQuery<RawColumns>($"SELECT \"PayloadJson\"::text AS \"Payload\", \"ResponseJson\"::text AS \"Response\" FROM integration.workload_commands WHERE \"Id\" = {id}")
            .SingleAsync());

    [Fact]
    public async Task A_pending_rows_payload_is_ciphertext_at_rest_and_readable_by_the_owner()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();

        await store.CreateAsync(row);

        (await RawAsync(db, row.Id)).Payload.Should().NotBeNull().And.NotContain(Secret);
        var pending = await store.GetPendingForInstanceAsync(Instance);
        pending.Deliverable.Single(r => r.Id == row.Id).PayloadJson.Should().Be(row.PayloadJson);
    }

    [Fact]
    public async Task A_pending_row_that_cannot_be_decrypted_is_reported_apart_and_does_not_block_the_others()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var instance = Guid.NewGuid();
        var readable = WorkloadCommand.Create(Guid.NewGuid(), instance, "turnOn", Guid.NewGuid(), "{\"a\":1}", Now.AddSeconds(1));
        var plaintext = WorkloadCommand.Create(Guid.NewGuid(), instance, "turnOn", Guid.NewGuid(), "{\"b\":2}", Now);
        await store.CreateAsync(readable);
        db.WorkloadCommands.Add(plaintext);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var pending = await store.GetPendingForInstanceAsync(instance);

        pending.Deliverable.Select(r => r.Id).Should().Equal(readable.Id);
        pending.Unreadable.Select(r => r.Id).Should().Equal(plaintext.Id);
        pending.Unreadable.Single().PayloadJson.Should().BeNull();
    }

    [Fact]
    public async Task A_terminal_row_whose_response_cannot_be_decrypted_reads_as_failed_instead_of_throwing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE integration.workload_commands SET \"State\" = 'Succeeded', \"ResponseJson\" = 'true'::jsonb WHERE \"Id\" = {row.Id}");

        var read = (await store.GetAsync(row.Id))!;

        read.State.Should().Be(WorkloadCommandState.Failed);
        read.ResponseJson.Should().BeNull();
    }

    [Fact]
    public async Task A_terminal_update_reports_whether_it_won()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);
        var first = (await store.GetAsync(row.Id))!;
        var second = (await store.GetAsync(row.Id))!;
        first.TimeOut(Now);
        second.CompleteWithResponse(true, "{}", null, Now);

        (await store.UpdateAsync(first)).Should().BeTrue();
        (await store.UpdateAsync(second)).Should().BeFalse();
    }

    [Fact]
    public async Task A_response_is_ciphertext_at_rest_and_reaches_the_awaiting_caller()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);
        var loaded = (await store.GetByCorrelationAsync(Instance, row.CorrelationId))!;
        loaded.CompleteWithResponse(true, $"{{\"dataset\":\"{Secret}\"}}", null, Now);

        await store.UpdateAsync(loaded);

        var raw = await RawAsync(db, row.Id);
        raw.Response.Should().NotBeNull().And.NotContain(Secret);
        raw.Payload.Should().BeNull("a terminal row no longer needs the request");
        var read = (await store.GetAsync(row.Id))!;
        read.State.Should().Be(WorkloadCommandState.Succeeded);
        read.ResponseJson.Should().Be($"{{\"dataset\":\"{Secret}\"}}");
    }

    [Fact]
    public async Task Claiming_a_row_for_delivery_clears_its_stored_payload()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);

        (await store.TryClaimForDeliveryAsync(row.Id)).Should().BeTrue();

        (await RawAsync(db, row.Id)).Payload.Should().BeNull();
    }

    [Fact]
    public async Task A_delivery_deadline_written_on_a_lagging_callers_clock_is_judged_on_the_database_clock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var instance = Guid.NewGuid();
        var lagging = WorkloadCommand.Create(Guid.NewGuid(), instance, "turnOn", Guid.NewGuid(), "{}", Now, Now.AddSeconds(30));
        var lapsed = WorkloadCommand.Create(Guid.NewGuid(), instance, "turnOff", Guid.NewGuid(), "{}", Now, Now);
        await store.CreateAsync(lagging);
        await store.CreateAsync(lapsed);

        (await store.ExpireOverdueAsync(instance)).Should().Be(1);

        (await store.TryClaimForDeliveryAsync(lagging.Id)).Should().BeTrue("the caller allowed 30 seconds, counted from when the database stored the row");
        (await store.GetAsync(lapsed.Id))!.State.Should().Be(WorkloadCommandState.TimedOut);
    }

    [Fact]
    public async Task A_delivery_failure_clears_the_stored_payload()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);
        await store.TryClaimForDeliveryAsync(row.Id);

        (await store.TryMarkDeliveryFailedAsync(row.Id, "no socket", Now)).Should().BeTrue();

        (await RawAsync(db, row.Id)).Payload.Should().BeNull();
    }

    [Fact]
    public async Task Scrubbing_clears_the_response_of_a_terminal_row_and_leaves_a_pending_row_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var done = NewRow();
        var waiting = NewRow();
        await store.CreateAsync(done);
        await store.CreateAsync(waiting);
        var loaded = (await store.GetAsync(done.Id))!;
        loaded.CompleteWithResponse(true, $"{{\"dataset\":\"{Secret}\"}}", null, Now);
        await store.UpdateAsync(loaded);

        await store.ScrubAsync(done.Id);
        await store.ScrubAsync(waiting.Id);

        (await RawAsync(db, done.Id)).Response.Should().BeNull();
        (await RawAsync(db, waiting.Id)).Payload.Should().NotBeNull("its owner has yet to deliver it");
    }

    [Fact]
    public async Task The_first_terminal_write_wins_and_a_late_one_cannot_overwrite_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var row = NewRow();
        await store.CreateAsync(row);
        var timedOut = (await store.GetAsync(row.Id))!;
        var answered = (await store.GetByCorrelationAsync(Instance, row.CorrelationId))!;
        timedOut.TimeOut(Now);
        answered.CompleteWithResponse(true, "{}", null, Now);

        await store.UpdateAsync(timedOut);
        await store.UpdateAsync(answered);

        (await store.GetAsync(row.Id))!.State.Should().Be(WorkloadCommandState.TimedOut);
    }

    [Fact]
    public async Task The_retention_sweep_removes_old_terminal_rows_and_abandoned_in_flight_rows_but_not_fresh_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db);
        var cutoff = Now.AddHours(-24);
        var oldDone = NewRow(createdAt: Now.AddHours(-48));
        var oldPending = NewRow(createdAt: Now.AddHours(-48));
        var oldDelivered = NewRow(createdAt: Now.AddHours(-48));
        var freshPending = NewRow(createdAt: Now.AddMinutes(-5));
        foreach (var row in new[] { oldDone, oldPending, oldDelivered, freshPending })
        {
            await store.CreateAsync(row);
        }

        await store.TryClaimForDeliveryAsync(oldDelivered.Id);
        var finished = (await store.GetAsync(oldDone.Id))!;
        finished.TimeOut(Now.AddHours(-47));
        await store.UpdateAsync(finished);

        var removed = await store.DeleteStaleAsync(cutoff);

        removed.Should().Be(3);
        (await store.GetAsync(freshPending.Id)).Should().NotBeNull();
        (await store.GetAsync(oldDone.Id)).Should().BeNull();
        (await store.GetAsync(oldPending.Id)).Should().BeNull();
        (await store.GetAsync(oldDelivered.Id)).Should().BeNull();
    }
}

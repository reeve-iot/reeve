using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateRolloutLedgerTests
{
    private const string Type = "matter";
    private const string Installed = "6.1.0";
    private const string Candidate = "6.2.0";
    private static readonly Guid Repository = Guid.NewGuid();
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    private readonly string database = Guid.NewGuid().ToString("n");

    private ReeveDbContext Db() => new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(database).Options);

    private async Task SeedSubscriptionAsync(int attempts = 0)
    {
        await using var db = Db();
        var sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), Type, Repository, Installed, PluginAutoUpdateMode.FollowLatestMinor, At);
        for (var i = 0; i < attempts; i++)
        {
            sub.CountAttempt(Candidate);
        }

        db.PluginAutoUpdateSubscriptions.Add(sub);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static PluginOperation Rollout(StoredPluginOperations operations, bool attempt)
    {
        var operation = operations.BeginAsync(
            new PluginOperationStart(
                PluginOperationKind.Update, Type, Repository, Installed, Candidate, Guid.Empty, attempt),
            TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return operation;
    }

    private async Task<PluginOperation> StartedAsync(bool attempt, bool committed = false, bool abandonRequested = false)
    {
        await using var db = Db();
        var operation = new PluginOperation(
            PluginOperationKind.Update, Type, Repository, Installed, Candidate, Guid.Empty, "replica-1", At, attempt);
        operation.EnterPool(At);
        operation.StartContainerUpdate(
            new PluginOperationCandidate(Candidate, default, null, null, null, [], [], [], null), [Guid.NewGuid()], At);
        if (committed)
        {
            operation.Commit(At);
        }

        if (abandonRequested)
        {
            operation.RequestAbandon(At);
        }

        db.PluginOperations.Add(operation);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return operation;
    }

    private async Task<bool> CloseAsync(PluginOperation judged, PluginOperationOutcome outcome)
    {
        await using var db = Db();
        var completed = outcome == PluginOperationOutcome.Completed;
        return await new StoredPluginOperations(db).ConcludeAsync(
            judged, outcome, completed ? null : "code", completed ? null : "Boom.", TestContext.Current.CancellationToken);
    }

    private async Task<(PluginAutoUpdateSubscription Sub, List<string> Audited)> ReadAsync()
    {
        await using var db = Db();
        return (
            await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken),
            await db.AuditEntries.AsNoTracking().Select(entry => entry.EventType).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(PluginOperationOutcome.Completed, true, true, 0, null, "plugin.autoupdate.applied")]
    [InlineData(PluginOperationOutcome.Completed, false, true, 1, null, null)]
    [InlineData(PluginOperationOutcome.RolledBack, true, false, 2, null, "plugin.autoupdate.applied")]
    [InlineData(PluginOperationOutcome.RolledBack, false, false, 1, null, null)]
    [InlineData(PluginOperationOutcome.RollbackFailed, true, false, 3, Candidate, "plugin.autoupdate.applied,plugin.autoupdate.blocked")]
    [InlineData(PluginOperationOutcome.RollbackFailed, false, false, 1, null, null)]
    [InlineData(PluginOperationOutcome.LastStepFailed, true, true, 3, Candidate, "plugin.autoupdate.applied,plugin.autoupdate.blocked")]
    [InlineData(PluginOperationOutcome.LastStepFailed, false, true, 1, null, null)]
    [InlineData(PluginOperationOutcome.Interrupted, true, false, 1, null, null)]
    [InlineData(PluginOperationOutcome.Interrupted, false, false, 1, null, null)]
    public async Task The_close_books_the_subscription_by_outcome_and_attempt(
        PluginOperationOutcome outcome, bool attempt, bool committed, int attempts, string? parked, string? audited)
    {
        await SeedSubscriptionAsync(attempts: 1);
        var operation = await StartedAsync(attempt, committed);

        (await CloseAsync(operation, outcome)).Should().BeTrue();

        var (sub, entries) = await ReadAsync();
        sub.AutoUpdateAttempts.Should().Be(attempts);
        sub.PendingApprovalVersion.Should().Be(parked);
        entries.Should().BeEquivalentTo(audited?.Split(',') ?? []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_abandoned_update_declines_its_version_whether_it_was_an_attempt_or_not(bool attempt)
    {
        await SeedSubscriptionAsync();
        var operation = await StartedAsync(attempt, abandonRequested: true);

        await CloseAsync(operation, PluginOperationOutcome.Abandoned);

        var (sub, entries) = await ReadAsync();
        sub.BaselineVersion.Should().Be(Candidate);
        entries.Should().Equal("plugin.autoupdate.abandoned");
    }

    [Fact]
    public async Task Attempts_that_spend_the_budget_park_the_version()
    {
        await SeedSubscriptionAsync(attempts: 2);
        var operation = await StartedAsync(attempt: true);

        await CloseAsync(operation, PluginOperationOutcome.RolledBack);

        var (sub, entries) = await ReadAsync();
        sub.AutoUpdateAttempts.Should().Be(3);
        sub.PendingApprovalVersion.Should().Be(Candidate);
        entries.Should().Contain("plugin.autoupdate.blocked");
    }

    [Fact]
    public async Task An_operation_the_installer_ended_is_not_booked_by_the_upkeep()
    {
        await SeedSubscriptionAsync();
        await using var db = Db();
        var operations = new StoredPluginOperations(db);
        var operation = Rollout(operations, attempt: true);
        await operations.DoneAsync(operation.Id, TestContext.Current.CancellationToken);

        var close = () => CloseAsync(operation, PluginOperationOutcome.Interrupted);

        await close.Should().ThrowAsync<PluginOperationEndedException>();
        (await ReadAsync()).Audited.Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_is_booked_once()
    {
        await SeedSubscriptionAsync();
        var operation = await StartedAsync(attempt: true);
        await CloseAsync(operation, PluginOperationOutcome.RolledBack);

        var again = () => CloseAsync(operation, PluginOperationOutcome.RolledBack);

        await again.Should().ThrowAsync<PluginOperationEndedException>();
        var (sub, entries) = await ReadAsync();
        sub.AutoUpdateAttempts.Should().Be(1);
        entries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_writer_holding_the_subscription_from_before_the_booking_cannot_overwrite_it()
    {
        await SeedSubscriptionAsync(attempts: 1);
        await using var stale = Db();
        var held = await stale.PluginAutoUpdateSubscriptions.SingleAsync(TestContext.Current.CancellationToken);
        await CloseAsync(await StartedAsync(attempt: true), PluginOperationOutcome.RolledBack);

        held.ResetAttempts();
        var save = () => stale.SaveChangesAsync(TestContext.Current.CancellationToken);

        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }
}

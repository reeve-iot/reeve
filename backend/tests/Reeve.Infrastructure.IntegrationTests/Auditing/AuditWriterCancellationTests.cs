using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Auditing;

namespace Reeve.Infrastructure.IntegrationTests.Auditing;

[Collection("InfrastructureIntegration")]
public sealed class AuditWriterCancellationTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task An_entry_for_a_carried_out_action_is_written_although_the_request_was_aborted()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_entry_for_a_carried_out_action_is_written_although_the_request_was_aborted));
        var writer = new AuditWriter(db, _clock, NullLogger<AuditWriter>.Instance);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        await writer.WriteAsync(new AuditEntry(null, "resource_index.synced", "ResourceIndex", Guid.NewGuid(), null), aborted.Token);

        (await db.AuditEntries.AsNoTracking().CountAsync(e => e.EventType == "resource_index.synced")).Should().Be(1);
    }

    [Fact]
    public async Task A_confirmed_write_reports_success_although_the_request_was_aborted()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_confirmed_write_reports_success_although_the_request_was_aborted));
        var writer = new AuditWriter(db, _clock, NullLogger<AuditWriter>.Instance);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        var written = await writer.TryWriteAsync(new AuditEntry(null, "secrets.resolve_failed", "SecretReference", null, null), aborted.Token);

        written.Should().BeTrue();
    }

    [Fact]
    public async Task An_audit_write_saves_only_the_audit_row_and_leaves_the_callers_pending_changes_pending()
    {
        var dbName = nameof(An_audit_write_saves_only_the_audit_row_and_leaves_the_callers_pending_changes_pending);
        await using var db = TestDbContextFactory.Create(dbName);
        var pending = new Reeve.Domain.Entities.User(Guid.NewGuid(), "pending-user", "Pending", null, Reeve.Domain.Entities.UserStatus.Active, false);
        db.Users.Add(pending);
        var writer = new AuditWriter(db, _clock, NullLogger<AuditWriter>.Instance);

        await writer.WriteAsync(new AuditEntry(null, "resource_index.synced", "ResourceIndex", Guid.NewGuid(), null));

        await using var other = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await other.AuditEntries.AsNoTracking().CountAsync(e => e.EventType == "resource_index.synced")).Should().Be(1);
        (await other.Users.AsNoTracking().AnyAsync(u => u.Id == pending.Id)).Should().BeFalse();
        db.Entry(pending).State.Should().Be(EntityState.Added);
    }

    [Fact]
    public async Task An_audit_write_inside_the_callers_transaction_is_rolled_back_with_it()
    {
        var dbName = nameof(An_audit_write_inside_the_callers_transaction_is_rolled_back_with_it);
        await using var db = TestDbContextFactory.Create(dbName);
        var writer = new AuditWriter(db, _clock, NullLogger<AuditWriter>.Instance);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await writer.WriteAsync(new AuditEntry(null, "resource_index.synced", "ResourceIndex", Guid.NewGuid(), null));
            await transaction.RollbackAsync();
        }

        await using var other = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await other.AuditEntries.AsNoTracking().CountAsync(e => e.EventType == "resource_index.synced")).Should().Be(0);
    }
}

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Auditing;

[Collection("InfrastructureIntegration")]
public sealed class AuditRetentionStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Entries_past_the_retention_are_deleted_and_newer_ones_stay()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.AuditEntries.AddRange(
            new AuditEntry(Guid.NewGuid(), null, "admin.test.old", "test", "Old entry", null, Now.AddDays(-31)),
            new AuditEntry(Guid.NewGuid(), null, "admin.test.new", "test", "New entry", null, Now.AddDays(-29)));
        await db.SaveChangesAsync();

        await new AuditRetentionStep(
            db, Options.Create(new AuditOptions { RetentionDays = 30 }), new FakeTimeProvider(Now),
            NullLogger<AuditRetentionStep>.Instance).RunAsync(CancellationToken.None);

        (await db.AuditEntries.AsNoTracking().Where(entry => entry.EventType.StartsWith("admin.test.")).Select(entry => entry.EventType).ToListAsync())
            .Should().Equal("admin.test.new");
    }
}

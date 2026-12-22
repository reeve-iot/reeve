using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Security;

[Collection("InfrastructureIntegration")]
public sealed class BlockedEgressRetentionStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Rows_past_the_retention_are_deleted_and_fresh_rows_stay()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.BlockedEgressEvents.AddRange(
            new BlockedEgressEvent(
                Guid.NewGuid(), "old.example", 443, "https", "10.0.0.1", "BlockedPrivateIp", "core:webhook",
                null, null, null, null, Now.AddDays(-121), Now.AddDays(-120), 1),
            new BlockedEgressEvent(
                Guid.NewGuid(), "fresh.example", 443, "https", "10.0.0.2", "BlockedPrivateIp", "core:webhook",
                null, null, null, null, Now.AddDays(-2), Now.AddDays(-1), 1));
        await db.SaveChangesAsync();

        await new BlockedEgressRetentionStep(
            db, Options.Create(new EgressLogOptions { RetentionDays = 90 }), new FakeTimeProvider(Now),
            NullLogger<BlockedEgressRetentionStep>.Instance).RunAsync(CancellationToken.None);

        (await db.BlockedEgressEvents.AsNoTracking().Select(blocked => blocked.Host).ToListAsync()).Should().Equal("fresh.example");
    }
}

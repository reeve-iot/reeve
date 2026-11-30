using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Security;

[Collection("InfrastructureIntegration")]
public sealed class BlockedEgressRetentionHostedServiceTests
{
    [Fact]
    public async Task PruneOnceAsync_deletes_rows_past_retention_and_keeps_fresh_rows()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        var now = DateTimeOffset.UtcNow;
        var options = new EgressLogOptions { RetentionDays = 90 };

        var oldRow = new BlockedEgressEvent(
            Guid.NewGuid(), "old.example", 443, "https", "10.0.0.1", "BlockedPrivateIp", "core:webhook",
            null, null, null, null, now.AddDays(-121), now.AddDays(-120), 1);
        var freshRow = new BlockedEgressEvent(
            Guid.NewGuid(), "fresh.example", 443, "https", "10.0.0.2", "BlockedPrivateIp", "core:webhook",
            null, null, null, null, now.AddDays(-2), now.AddDays(-1), 1);
        db.BlockedEgressEvents.AddRange(oldRow, freshRow);
        await db.SaveChangesAsync();

        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var clock = new TestClock(now);
        var service = new BlockedEgressRetentionHostedService(
            scopeFactory, Options.Create(options), clock, NullLogger<BlockedEgressRetentionHostedService>.Instance);

        var deleted = await service.PruneOnceAsync(CancellationToken.None);

        deleted.Should().Be(1);
        var remaining = await db.BlockedEgressEvents.AsNoTracking().ToListAsync();
        remaining.Should().ContainSingle().Which.Host.Should().Be("fresh.example");
    }
}

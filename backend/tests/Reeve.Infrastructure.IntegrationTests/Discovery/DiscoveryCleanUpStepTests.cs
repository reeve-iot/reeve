using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryCleanUpStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Inventory_not_seen_within_the_window_is_deleted_and_a_row_at_its_edge_stays()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.NodeHardwareInventoryItems.AddRange(
            Item("node-1", "/dev/serial/by-id/usb-fresh", Now),
            Item("node-1", "/dev/serial/by-id/usb-edge", Now - TimeSpan.FromMinutes(60)),
            Item("node-1", "/dev/serial/by-id/usb-stale", Now - TimeSpan.FromHours(3)),
            Item("node-2", "/dev/serial/by-id/usb-stale2", Now - TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();

        await Step(db, new DiscoveryOptions { InventoryTtlMinutes = 60 }).RunAsync(CancellationToken.None);

        (await db.NodeHardwareInventoryItems.AsNoTracking().Select(item => item.DevicePath).ToListAsync())
            .Should().BeEquivalentTo("/dev/serial/by-id/usb-fresh", "/dev/serial/by-id/usb-edge");
    }

    private static DiscoveryCleanUpStep Step(ReeveDbContext db, DiscoveryOptions options) =>
        new(db, Options.Create(options), new FakeTimeProvider(Now), NullLogger<DiscoveryCleanUpStep>.Instance);

    private static NodeHardwareInventoryItem Item(string node, string path, DateTimeOffset lastSeen) =>
        new(Guid.NewGuid(), node, "usb-serial", path, "L", null, firstSeenUtc: lastSeen, lastSeenUtc: lastSeen);
}

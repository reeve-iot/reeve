using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryInventoryCleanupTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);

    private static NodeHardwareInventoryItem Item(string node, string path, DateTimeOffset lastSeen) =>
        new(Guid.NewGuid(), node, "usb-serial", path, "L", null, firstSeenUtc: lastSeen, lastSeenUtc: lastSeen);

    [Fact]
    public async Task Sweep_deletes_stale_inventory_rows_and_keeps_fresh_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var staleBefore = Now - TimeSpan.FromMinutes(60);

        db.NodeHardwareInventoryItems.Add(Item("node-1", "/dev/serial/by-id/usb-fresh", Now));
        db.NodeHardwareInventoryItems.Add(Item("node-1", "/dev/serial/by-id/usb-stale", Now - TimeSpan.FromHours(3)));
        db.NodeHardwareInventoryItems.Add(Item("node-2", "/dev/serial/by-id/usb-stale2", Now - TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();

        var deleted = await DiscoveryCleanupJob.SweepStaleInventoryAsync(db, staleBefore, CancellationToken.None);

        deleted.Should().Be(2);
        var remaining = await db.NodeHardwareInventoryItems.AsNoTracking().Select(i => i.DevicePath).ToListAsync();
        remaining.Should().ContainSingle().Which.Should().Be("/dev/serial/by-id/usb-fresh");
    }

    [Fact]
    public async Task Sweep_keeps_a_row_seen_exactly_at_the_cutoff()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var staleBefore = Now - TimeSpan.FromMinutes(60);

        db.NodeHardwareInventoryItems.Add(Item("node-1", "/dev/serial/by-id/usb-edge", staleBefore));
        await db.SaveChangesAsync();

        var deleted = await DiscoveryCleanupJob.SweepStaleInventoryAsync(db, staleBefore, CancellationToken.None);

        deleted.Should().Be(0, "a row seen exactly at the cutoff is still within the window");
        (await db.NodeHardwareInventoryItems.AsNoTracking().ToListAsync()).Should().ContainSingle();
    }
}

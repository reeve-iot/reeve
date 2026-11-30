using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class NodeHardwareInventoryStoreTests
{
    private const string Node = "node-1";
    private const string FreshPath = "/dev/serial/by-id/usb-fresh";
    private const string StalePath = "/dev/serial/by-id/usb-stale";
    private static readonly DateTimeOffset Now = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    private static NodeHardwareInventoryStore CreateStore(ReeveDbContext db, int ttlMinutes = 60) =>
        new(db, Options.Create(new DiscoveryOptions { InventoryTtlMinutes = ttlMinutes }), new TestClock(Now));

    private static NodeHardwareInventoryItem Item(string path, DateTimeOffset lastSeen) =>
        new(Guid.NewGuid(), Node, "usb-serial", path, "L", null, firstSeenUtc: lastSeen, lastSeenUtc: lastSeen);

    private static async Task<ReeveDbContext> SeedAsync(int ttlMinutes)
    {
        var db = await TestDbContextFactory.CreateAsync();
        db.NodeHardwareInventoryItems.Add(Item(FreshPath, Now));
        db.NodeHardwareInventoryItems.Add(Item(StalePath, Now - TimeSpan.FromMinutes(ttlMinutes + 30)));
        await db.SaveChangesAsync();
        return db;
    }

    [Fact]
    public async Task GetForNode_returns_fresh_and_hides_stale()
    {
        await using var db = await SeedAsync(60);
        var store = CreateStore(db, 60);

        var items = await store.GetForNodeAsync(Node, CancellationToken.None);

        items.Select(i => i.DevicePath).Should().ContainSingle().Which.Should().Be(FreshPath);
    }

    [Fact]
    public async Task GetAll_returns_fresh_and_hides_stale()
    {
        await using var db = await SeedAsync(60);
        var store = CreateStore(db, 60);

        var items = await store.GetAllAsync(CancellationToken.None);

        items.Select(i => i.DevicePath).Should().ContainSingle().Which.Should().Be(FreshPath);
    }

    [Fact]
    public async Task FindByDevicePath_spans_nodes_and_hides_a_stale_sighting()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.NodeHardwareInventoryItems.Add(new NodeHardwareInventoryItem(
            Guid.NewGuid(), "node-1", "gpu-render", FreshPath, "L", null, Now, Now));
        db.NodeHardwareInventoryItems.Add(new NodeHardwareInventoryItem(
            Guid.NewGuid(), "node-2", "gpu-render", FreshPath, "L", null, Now, Now));
        var vanished = Now - TimeSpan.FromMinutes(90);
        db.NodeHardwareInventoryItems.Add(new NodeHardwareInventoryItem(
            Guid.NewGuid(), "node-3", "gpu-render", FreshPath, "L", null, vanished, vanished));
        await db.SaveChangesAsync();
        var store = CreateStore(db, 60);

        var rows = await store.FindByDevicePathAsync(FreshPath, CancellationToken.None);

        rows.Select(r => r.NodeName).Should().Equal("node-1", "node-2");
    }

    [Fact]
    public async Task Find_still_locates_a_stale_row_so_the_ingestor_can_refresh_it()
    {
        await using var db = await SeedAsync(60);
        var store = CreateStore(db, 60);

        var found = await store.FindAsync(Node, StalePath, CancellationToken.None);

        found.Should().NotBeNull();
    }
}

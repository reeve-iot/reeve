using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class RehomeCarryStatementsTests
{
    private static readonly DateTimeOffset Before = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("""{"isExposed": true, "matterBridgeName": "Kitchen", "vendorKey": "v"}""", """{"vendorKey": "v"}""")]
    [InlineData("""{"isExposed": null, "matterBridgeName": 3, "vendorKey": null}""", """{"vendorKey": null}""")]
    [InlineData("""{"isExposed": "yes", "matterBridgeName": ["a"]}""", "{}")]
    [InlineData("""{"isExposed": false, "vendorKey": 1}""", """{"vendorKey": 1}""")]
    [InlineData("""{"matterBridgeName": {"deep": {"isExposed": true}}, "other": 2}""", """{"other": 2}""")]
    public async Task Strip_removes_the_flag_and_the_exported_name_whatever_their_values_and_keeps_every_other_key(string stored, string expected)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, stored);

        var stripped = await RehomeCarry.StripAsync(db, device, Now, new ModelChangeEntries(), CancellationToken.None);

        stripped.Should().Be(1);
        var row = await RowAsync(db, device);
        JsonNode.DeepEquals(JsonNode.Parse(row!.MetadataJson!.RootElement.GetRawText()), JsonNode.Parse(expected)).Should().BeTrue();
        row.UpdatedAtUtc.Should().Be(Now);
    }

    [Theory]
    [InlineData("""{"vendorKey": "v"}""")]
    [InlineData("{}")]
    [InlineData("""{"IsExposed": true, "matterBridgeNames": 1, "nested": {"isExposed": true}}""")]
    public async Task Strip_leaves_a_document_without_either_key_and_its_timestamp_alone(string stored)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, stored);

        var stripped = await RehomeCarry.StripAsync(db, device, Now, new ModelChangeEntries(), CancellationToken.None);

        stripped.Should().Be(0);
        var row = await RowAsync(db, device);
        JsonNode.DeepEquals(JsonNode.Parse(row!.MetadataJson!.RootElement.GetRawText()), JsonNode.Parse(stored)).Should().BeTrue();
        row.UpdatedAtUtc.Should().Be(Before);
    }

    [Fact]
    public async Task Strip_skips_a_row_whose_blob_is_SQL_NULL()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, null);

        (await RehomeCarry.StripAsync(db, device, Now, new ModelChangeEntries(), CancellationToken.None)).Should().Be(0);

        var row = await RowAsync(db, device);
        row!.MetadataJson.Should().BeNull();
        row.UpdatedAtUtc.Should().Be(Before);
    }

    [Fact]
    public async Task Strip_touches_only_the_named_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, """{"isExposed": true}""");
        var neighbour = await SeedAsync(db, """{"isExposed": true, "matterBridgeName": "Other"}""");

        (await RehomeCarry.StripAsync(db, device, Now, new ModelChangeEntries(), CancellationToken.None)).Should().Be(1);

        (await RowAsync(db, neighbour))!.MetadataJson!.RootElement.GetRawText().Should().Contain("isExposed");
        (await RowAsync(db, neighbour))!.UpdatedAtUtc.Should().Be(Before);
    }

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("{ }", 1)]
    [InlineData("""{"vendorKey": "v"}""", 0)]
    [InlineData("""{"nested": {}}""", 0)]
    public async Task DeleteEmpty_removes_a_row_only_when_the_document_is_the_empty_object(string stored, int deleted)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, stored);

        (await RehomeCarry.DeleteEmptyAsync(db, device, new ModelChangeEntries(), CancellationToken.None)).Should().Be(deleted);

        (await RowAsync(db, device) is null).Should().Be(deleted == 1);
    }

    [Fact]
    public async Task DeleteEmpty_keeps_a_SQL_NULL_blob_and_a_neighbours_empty_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var nullBlob = await SeedAsync(db, null);
        var neighbour = await SeedAsync(db, "{}");

        (await RehomeCarry.DeleteEmptyAsync(db, nullBlob, new ModelChangeEntries(), CancellationToken.None)).Should().Be(0);

        (await RowAsync(db, nullBlob)).Should().NotBeNull();
        (await RowAsync(db, neighbour)).Should().NotBeNull();
    }

    [Fact]
    public async Task Stripping_the_last_owned_keys_then_deleting_empty_removes_the_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, """{"isExposed": true, "matterBridgeName": "Kitchen"}""");

        var stripped = await RehomeCarry.StripAsync(db, device, Now, new ModelChangeEntries(), CancellationToken.None);
        var emptied = await RehomeCarry.DeleteEmptyAsync(db, device, new ModelChangeEntries(), CancellationToken.None);

        (stripped, emptied).Should().Be((1, 1));
        (await RowAsync(db, device)).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"isExposed": true, "vendorKey": "v"}""", true)]
    [InlineData("""{"vendorKey": "v"}""", false)]
    public async Task Strip_tells_the_change_log_only_when_it_removed_something(string stored, bool carried)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, stored);

        var log = await FlushedAsync(db, entries => RehomeCarry.StripAsync(db, device, Now, entries, CancellationToken.None));

        log.Carries("matter_bridge", device).Should().Be(carried);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"vendorKey": "v"}""", false)]
    public async Task DeleteEmpty_tells_the_change_log_only_when_it_deleted_a_row(string stored, bool carried)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = await SeedAsync(db, stored);

        var log = await FlushedAsync(db, entries => RehomeCarry.DeleteEmptyAsync(db, device, entries, CancellationToken.None));

        log.Carries("matter_bridge", device).Should().Be(carried);
    }

    private static async Task<RecordingChangeLog> FlushedAsync(ReeveDbContext db, Func<ModelChangeEntries, Task<int>> statement)
    {
        var entries = new ModelChangeEntries();
        var log = new RecordingChangeLog();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await statement(entries);
        await entries.AppendAsync(transaction, log, CancellationToken.None);
        return log;
    }

    private static async Task<Guid> SeedAsync(ReeveDbContext db, string? document)
    {
        var instanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", "Outlet", null, Before);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Outlet", "Kitchen", null, source, Before));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, instanceId, document is null ? null : JsonDocument.Parse(document), Before));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return deviceId;
    }

    private static Task<DeviceCloudExposure?> RowAsync(ReeveDbContext db, Guid deviceId) =>
        db.DeviceCloudExposures.AsNoTracking().SingleOrDefaultAsync(row => row.LogicalDeviceId == deviceId);
}

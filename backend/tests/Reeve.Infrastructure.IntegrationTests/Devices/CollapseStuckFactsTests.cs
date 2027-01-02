using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class CollapseStuckFactsTests
{
    [Fact]
    public async Task The_facts_name_the_reporting_source_the_device_and_the_replaced_devices_that_still_exist()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var strip = new DeviceSource(pluginId, "strip", "Light", null, DateTimeOffset.UtcNow);
        var plug = new DeviceSource(pluginId, "plug-a", "Light", null, DateTimeOffset.UtcNow);
        var stripDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Strip device", null, strip, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(stripDevice);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Plug device", null, plug, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(strip.Id, ["plug-a", "plug-gone"], CancellationToken.None);

        facts.Should().NotBeNull();
        facts!.PluginInstanceId.Should().Be(pluginId);
        facts.PluginSourceId.Should().Be("strip");
        facts.DeviceName.Should().Be("Strip device");
        facts.ReplacedNames.Should().Equal("plug-a");
    }

    [Fact]
    public async Task A_removed_reporting_source_reads_as_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(Guid.NewGuid(), [], CancellationToken.None);

        facts.Should().BeNull();
    }

    [Fact]
    public async Task The_device_named_is_the_one_that_owns_the_source_now_not_the_one_the_row_was_enqueued_for()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var strip = new DeviceSource(pluginId, "strip", "Light", null, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Current owner", null, strip, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(strip.Id, [], CancellationToken.None);

        facts!.DeviceName.Should().Be("Current owner");
    }
}

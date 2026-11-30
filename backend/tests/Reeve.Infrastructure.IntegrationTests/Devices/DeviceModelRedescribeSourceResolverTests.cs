using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelRedescribeSourceResolverTests
{
    [Fact]
    public async Task A_source_resolves_to_its_plugin_instance_external_id_and_logical_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pluginInstanceId = Guid.NewGuid();
        db.SeedPluginInstance(pluginInstanceId);
        var source = new DeviceSource(pluginInstanceId, "ext-1", "Light", "1.0.0", DateTimeOffset.UtcNow);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();

        var resolved = await new DeviceModelRedescribeSourceResolver(db).ResolveAsync(source.Id, CancellationToken.None);

        resolved.Should().Be(new DeviceModelRedescribeSource(pluginInstanceId, "ext-1", device.Id));
        (await new DeviceModelRedescribeSourceResolver(db).ResolveAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_source_whose_device_link_was_cleared_resolves_to_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var pluginInstanceId = Guid.NewGuid();
        db.SeedPluginInstance(pluginInstanceId);
        var source = new DeviceSource(pluginInstanceId, "ext-1", "Light", "1.0.0", DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        db.Entry(source).Property("LogicalDeviceId").CurrentValue = null;
        await db.SaveChangesAsync();

        (await new DeviceModelRedescribeSourceResolver(db).ResolveAsync(source.Id, CancellationToken.None)).Should().BeNull();
    }
}

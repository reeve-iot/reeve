using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceMappingTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);

    private static ReeveDbContext CreateContext(string dbName, bool ensureFresh = false)
    {
        return TestDbContextFactory.Create(dbName, ensureFresh);
    }

    [Fact]
    public async Task LogicalDevice_persists_scalar_fields()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var homeId = Guid.NewGuid();
            context.SeedHome(homeId);
            var room = new Room(Guid.NewGuid(), homeId, "Living Room", 1, "sofa", _now);
            context.Rooms.Add(room);
            await context.SaveChangesAsync();

            var device = new LogicalDevice(id, "Light", "Bulb", room.Id, source, _now);
            context.LogicalDevices.Add(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
            device.DeviceType.Should().Be("Light");
            device.FriendlyName.Should().Be("Bulb");
            device.RoomId.Should().NotBeNull();
            device.FailoverPolicy.Should().Be(FailoverPolicy.PreferPrimary);
            device.CreatedAtUtc.Should().Be(_now);
            device.UpdatedAtUtc.Should().Be(_now);
        }
    }

    [Fact]
    public async Task DeviceSource_persists_with_priority_order()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var source1 = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);
        var source2 = new DeviceSource(Guid.NewGuid(), "ext-2", "Light", "v1", _now);
        var source3 = new DeviceSource(Guid.NewGuid(), "ext-3", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var device = new LogicalDevice(id, "Light", "Bulb", null, source1, _now);
            device.AttachSource(source2, _now);
            device.AttachSource(source3, _now);
            context.LogicalDevices.Add(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
            var sources = device.Sources.OrderBy(s => s.Priority).ToList();
            sources.Should().HaveCount(3);
            sources[0].ExternalId.Should().Be("ext-1");
            sources[1].ExternalId.Should().Be("ext-2");
            sources[2].ExternalId.Should().Be("ext-3");
        }
    }

    [Fact]
    public async Task DeviceSource_capabilities_persist_as_json_collection()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var caps = new List<DeviceCapabilityDto>
        {
            new("onoff", "On/Off", true),
            new("brightness", "Brightness", true),
            new("temp", "Temperature", false)
        };
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var device = new LogicalDevice(id, "Light", "Bulb", null, source, _now);
            device.RecordSourceCapabilities(source.Id, caps, _now);
            context.LogicalDevices.Add(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
            var reloadedSource = device.Sources.Single();
            reloadedSource.Capabilities.Should().BeEquivalentTo(caps, options => options.WithStrictOrdering());
        }
    }

    [Fact]
    public async Task Removing_LogicalDevice_cascades_to_DeviceSources()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var device = new LogicalDevice(id, "Light", "Bulb", null, source, _now);
            context.LogicalDevices.Add(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
            context.LogicalDevices.Remove(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            (await context.LogicalDevices.AnyAsync()).Should().BeFalse();
            (await context.Set<DeviceSource>().AnyAsync()).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Detaching_a_source_does_not_cascade_delete_when_reattached_elsewhere()
    {
        var dbName = Guid.NewGuid().ToString();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), "ext-shared", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var device1 = new LogicalDevice(id1, "Light", "Device 1", null, source, _now);
            device1.AttachSource(new DeviceSource(Guid.NewGuid(), "shared-2", "Light", "v1", _now), _now);
            var device2 = new LogicalDevice(id2, "Light", "Device 2", null, new DeviceSource(Guid.NewGuid(), "other", "Light", "v1", _now), _now);
            context.LogicalDevices.AddRange(device1, device2);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var d1 = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id1);
            var d2 = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id2);

            var detached = d1.DetachSource(source.Id, _now);
            d2.AttachSource(detached, _now);

            context.LogicalDevices.Remove(d1);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            (await context.LogicalDevices.AnyAsync(d => d.Id == id1)).Should().BeFalse();
            var d2 = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id2);
            d2.Sources.Should().Contain(s => s.ExternalId == "ext-shared");
        }
    }

    [Fact]
    public async Task LastActiveSourceId_persists()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);

        using (var context = CreateContext(dbName, true))
        {
            var device = new LogicalDevice(id, "Light", "Bulb", null, source, _now);
            context.LogicalDevices.Add(device);
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext(dbName))
        {
            var device = await context.LogicalDevices.SingleAsync(d => d.Id == id);
            device.LastActiveSourceId.Should().Be(source.Id);
        }
    }

    [Fact]
    public async Task MergeSuggestion_dismissed_flag_round_trips()
    {
        var dbName = Guid.NewGuid().ToString();
        var suggestionId = Guid.NewGuid();

        using (var context = CreateContext(dbName, true))
        {
            var leftId = Guid.NewGuid();
            var rightId = Guid.NewGuid();
            context.SeedLogicalDevices(leftId, rightId);
            var suggestion = new MergeSuggestion(leftId, rightId, MergeMatchKind.Ieee, "0xabcd", _now);
            suggestion.Dismiss(_now.AddMinutes(1));
            context.MergeSuggestions.Add(suggestion);
            await context.SaveChangesAsync();
            suggestionId = suggestion.Id;
        }

        using (var context = CreateContext(dbName))
        {
            var reloaded = await context.MergeSuggestions.SingleAsync(s => s.Id == suggestionId);
            reloaded.Dismissed.Should().BeTrue();
            reloaded.DismissedAtUtc.Should().Be(_now.AddMinutes(1));
        }
    }

    [Fact]
    public void Model_has_unique_indexes_defined()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateContext(dbName, true);
        var model = context.Model;

        var sourceEntity = model.FindEntityType(typeof(DeviceSource))!;
        var sourceIndex = sourceEntity.GetIndexes().Should().ContainSingle(i => i.IsUnique).Subject;
        sourceIndex.Properties.Select(p => p.Name).Should().Contain(new[] { "PluginInstanceId", "ExternalId" });

        var suggestionEntity = model.FindEntityType(typeof(MergeSuggestion))!;
        var suggestionIndex = suggestionEntity.GetIndexes().Should().ContainSingle(i => i.IsUnique && i.GetDatabaseName() == "IX_merge_suggestions_pair_kind").Subject;
        suggestionIndex.Properties.Select(p => p.Name).Should().Contain(new[] { "LeftLogicalDeviceId", "RightLogicalDeviceId", "MatchKind" });
    }

    [Fact]
    public void ToDto_populates_plugin_attribution_from_lookup()
    {
        var pluginInstanceId = Guid.NewGuid();
        var source = new DeviceSource(pluginInstanceId, "ext-1", "Light", "v1", _now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Bulb", null, source, _now);
        var plugins = FakePluginConfigView.Config(
            instances: PluginInstanceState.Build([(pluginInstanceId, "esphome", true, 1, "bt-esp")], null));

        var dto = device.ToDto(_now, new AutomationFreshnessOptions(), UnwrittenDeviceStates.None, plugins);

        var mappedSource = dto.Sources.Single();
        mappedSource.PluginInstanceId.Should().Be(pluginInstanceId);
        mappedSource.PluginTypeId.Should().Be("esphome");
        mappedSource.PluginDisplayName.Should().Be("bt-esp");
    }

    [Fact]
    public void ToDto_leaves_plugin_attribution_null_when_instance_not_in_lookup()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "v1", _now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Bulb", null, source, _now);

        var dto = device.ToDto(_now, new AutomationFreshnessOptions(), UnwrittenDeviceStates.None, FakePluginConfigView.Config());

        var mappedSource = dto.Sources.Single();
        mappedSource.PluginTypeId.Should().BeNull();
        mappedSource.PluginDisplayName.Should().BeNull();
    }

    [Fact]
    public async Task MergeSuggestion_persists_canonical_ordering()
    {
        var dbName = Guid.NewGuid().ToString();
        var id1 = new Guid("11111111-1111-1111-1111-111111111111");
        var id2 = new Guid("22222222-2222-2222-2222-222222222222");
        var suggestionId = Guid.NewGuid();

        using (var context = CreateContext(dbName, true))
        {
            context.SeedLogicalDevices(id1, id2);
            var suggestion = new MergeSuggestion(id2, id1, MergeMatchKind.Ieee, "0xabcd", _now);
            context.MergeSuggestions.Add(suggestion);
            await context.SaveChangesAsync();
            suggestionId = suggestion.Id;
        }

        using (var context = CreateContext(dbName))
        {
            var reloaded = await context.MergeSuggestions.SingleAsync(s => s.Id == suggestionId);
            reloaded.LeftLogicalDeviceId.Should().Be(id1);
            reloaded.RightLogicalDeviceId.Should().Be(id2);
            reloaded.Dismissed.Should().BeFalse();
        }
    }
}

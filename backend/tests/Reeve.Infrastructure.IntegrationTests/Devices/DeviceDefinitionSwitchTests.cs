using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using LightDevice = Reeve.Contracts.Devices.Canonical.LightDevice;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceDefinitionSwitchTests
{
    private const string Brightness = "light.brightness";
    private const string IsOn = "light.isOn";

    [Fact]
    public async Task A_source_switch_publishes_the_values_of_the_new_source_and_a_read_describes_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var now = clock.UtcNow;
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "lamp-main", "Lamp", "Light", null, DeviceAvailability.Online, now, instanceId);
        var backup = new DeviceSource(instanceId, "lamp-backup", "Light", "1.0", now);
        device.AttachSource(backup, now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Online, now);
        await db.SaveChangesAsync();
        var main = device.Sources.Single(source => source.ExternalId == "lamp-main");
        db.DeviceCurrentStates.AddRange(
            StateOf(main, now, new CapabilityAvailability(Brightness, CapabilityKind.Number, true, "Brightness")),
            StateOf(backup, now, new CapabilityAvailability(IsOn, CapabilityKind.Toggle, true, "Power")));
        await db.SaveChangesAsync();
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, now);
        await db.SaveChangesAsync();
        device.ActiveSourceId.Should().Be(backup.Id);

        var typedFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var published = new System.Collections.Concurrent.ConcurrentQueue<(string[] Keys, Guid SourceId)>();
        typedFeed.SubscribeCanonical((_, state, stamp, _) =>
        {
            published.Enqueue(([.. state.Keys], stamp.SourceId));
            return Task.CompletedTask;
        });
        await using var provider = Provider(db, clock, typedFeed);
        clock.UtcNow = now.AddMinutes(1);

        await provider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync([deviceId]);

        var values = published.Should().ContainSingle().Subject;
        values.SourceId.Should().Be(backup.Id);
        values.Keys.Should().BeEquivalentTo([IsOn]);
        var definition = await DeviceDefinitions.ReadAsync(db, clock, deviceId);
        definition.AvailabilityDescriptor!.Capabilities.Select(capability => capability.Key).Should().BeEquivalentTo([IsOn]);
    }

    [Fact]
    public async Task With_every_source_offline_a_read_describes_the_device_by_the_best_priority_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var now = clock.UtcNow;
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "lamp-main", "Lamp", "Light", null, DeviceAvailability.Online, now, instanceId);
        var backup = new DeviceSource(instanceId, "lamp-backup", "Light", "1.0", now);
        device.AttachSource(backup, now);
        await db.SaveChangesAsync();
        var main = device.Sources.Single(source => source.ExternalId == "lamp-main");
        db.DeviceCurrentStates.AddRange(
            StateOf(main, now, new CapabilityAvailability(Brightness, CapabilityKind.Number, true, "Brightness")),
            StateOf(backup, now.AddMinutes(1), new CapabilityAvailability(IsOn, CapabilityKind.Toggle, true, "Power")));
        await db.SaveChangesAsync();
        device.RecordSourceHealth(main.Id, SourceHealth.Offline, now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Offline, now);
        await db.SaveChangesAsync();
        device.ActiveSourceId.Should().BeNull();

        var definition = await DeviceDefinitions.ReadAsync(db, clock, deviceId);

        definition.AvailabilityDescriptor!.Capabilities.Select(capability => capability.Key).Should().Equal(Brightness);
    }

    private static ServiceProvider Provider(ReeveDbContext db, TestClock clock, InfrastructureTypedDeviceStateFeed typedFeed)
    {
        var connectionString = db.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ReeveDbContext(
            TestContextOptions.Plain(connectionString).Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates>(provider =>
            new FakeLiveDeviceStates(provider.GetRequiredService<IServiceScopeFactory>()));
        services.AddActiveSourceSwitches(typedFeed);
        return services.BuildServiceProvider();
    }

    private static DeviceCurrentState StateOf(DeviceSource source, DateTimeOffset now, CapabilityAvailability capability)
    {
        var state = new LightDevice(Guid.NewGuid(), source.ExternalId, "Lamp", Online: true, now, IsOn: true, Brightness: 50);
        return new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), JsonSerializerOptions.Web),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(DeviceType.Light, [capability]), CapabilityDescriptorSerialization.Options));
    }
}

using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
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
    public async Task A_source_switch_sends_the_definition_and_then_the_values_of_the_new_source()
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

        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<object>();
        notifier.NotifyDeviceDefinitionChangedAsync(Arg.Do<DeviceDefinitionChangedEvent>(sent.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(sent.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = Provider(db, clock, notifier);
        clock.UtcNow = now.AddMinutes(1);

        await provider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync([deviceId]);

        sent.Select(message => message.GetType())
            .Should().Equal(typeof(DeviceDefinitionChangedEvent), typeof(DeviceStateChangedEvent));
        var values = sent.OfType<DeviceStateChangedEvent>().Single();
        values.DeviceSourceId.Should().Be(backup.Id);
        values.CanonicalState!.Keys.Should().BeEquivalentTo([IsOn]);
        values.SourceCanonicalState!.Keys.Should().BeEquivalentTo([IsOn]);
        values.CapturedAtUtc.Should().Be(now);
        var definition = sent.OfType<DeviceDefinitionChangedEvent>().Single();
        definition.AvailabilityDescriptor!.Capabilities.Select(capability => capability.Key).Should().BeEquivalentTo([IsOn]);
        await definition.ShouldEqualRestAsync(db, clock);
    }

    [Fact]
    public async Task With_every_source_offline_REST_and_the_definition_describe_the_device_by_the_best_priority_source()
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
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var sent = DeviceDefinitions.Capture(notifier);

        await DeviceDefinitions.Announcer(db, notifier).AnnounceAsync([deviceId]);

        var definition = sent.Should().ContainSingle().Subject;
        definition.AvailabilityDescriptor!.Capabilities.Select(capability => capability.Key).Should().Equal(Brightness);
        await definition.ShouldEqualRestAsync(db, clock);
    }

    private static ServiceProvider Provider(ReeveDbContext db, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        var connectionString = db.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton<Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates>(new FakeLiveDeviceStates());
        services.AddActiveSourceSwitches();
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

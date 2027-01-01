using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using System.Text.Json;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateExposureTests
{
    private const string Exposed = """{"isExposed": true, "matterBridgeName": "Hall"}""";

    private static CapabilityAvailabilityDescriptor Gangs(int count, bool controllable = true) => new(DeviceType.Switch,
    [
        new CapabilityAvailability("switch.channels", CapabilityKind.Channel, controllable, "Channels")
        {
            Channels = Enumerable.Range(1, count).Select(number => new ChannelDeclaration(number, $"gang-{number}", $"Gang {number}")).ToArray(),
        },
    ]);

    private sealed class Rig
    {
        public IChangeChannel Changes { get; } = Substitute.For<IChangeChannel>();
        public IDeviceModelAlerts Alerts { get; } = Substitute.For<IDeviceModelAlerts>();
        public Guid DeviceId { get; init; }
        public DeviceSource Active { get; init; } = null!;
        public DeviceSource? Other { get; init; }
        public string Name { get; init; } = "";

        public DeviceModelGate Gate(ReeveDbContext db)
        {
            var signal = Substitute.For<IDeviceModelJobSignal>();
            return GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal,
                new DeviceRehomeAnnouncer(Alerts), new DeviceExposureAnnouncer(Alerts));
        }

        public Task<ReeveDbContext> OpenAsync() => TestDbContextFactory.CreateAsync(Name, ensureFresh: false, ensureCreated: false);

        public ReeveDbContext OpenWatched() => WatchedDbContext.Create(Name, Changes, ensureFresh: false);

        public async Task<string> MatterRowsAsync()
        {
            await using var db = await OpenAsync();
            return JsonSerializer.Serialize(await MatterBridgeStateLoader.LoadAsync(db, CancellationToken.None));
        }
    }

    private static async Task<Rig> SeedAsync(string name, bool exposed, bool twoSources = false, CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var active = new DeviceSource(pluginId, $"active-{name}", "Switch", null, DateTimeOffset.UtcNow);
        var other = twoSources ? new DeviceSource(pluginId, $"other-{name}", "Switch", null, DateTimeOffset.UtcNow) : null;
        var device = new LogicalDevice(deviceId, "Switch", "Hall", null, active, DateTimeOffset.UtcNow);
        if (other is not null) device.AttachSource(other, DateTimeOffset.UtcNow.AddTicks(1));
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        seed.SeedPluginInstance(pluginId);
        seed.LogicalDevices.Add(device);
        foreach (var source in new[] { active, other }.OfType<DeviceSource>())
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor ?? Gangs(2), CapabilityDescriptorSerialization.Options)));
        if (exposed) seed.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, pluginId, JsonDocument.Parse(Exposed), DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync();
        return new Rig { DeviceId = deviceId, Active = active, Other = other, Name = name };
    }

    private static async Task<ExposureAnnotation> AnnotationOfAsync(ReeveDbContext db, Guid eventId) =>
        ExposureAnnotationJson.Deserialize((await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.Id == eventId)).Exposure);

    [Fact]
    public async Task Removing_a_gang_of_an_exposed_devices_active_source_records_the_annotation_and_announces_the_alert_after_the_commit()
    {
        var rig = await SeedAsync($"{nameof(Removing_a_gang_of_an_exposed_devices_active_source_records_the_annotation_and_announces_the_alert_after_the_commit)}-{Guid.NewGuid():N}", exposed: true);
        var seenWhenTold = false;
        rig.Alerts.DeviceExposureChangedAsync(Arg.Any<DeviceExposureAnnouncement>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var other = await rig.OpenAsync();
            seenWhenTold = await other.DeviceModelEvents.AsNoTracking().AnyAsync(item => item.DeviceId == rig.DeviceId);
        });

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        var annotation = await AnnotationOfAsync(db, result.EventId!.Value);
        annotation.Entries.Should().ContainSingle(entry => entry.Change == ExposureChange.Removed && entry.ChannelNumber == 2);
        annotation.WarrantsAlert.Should().BeTrue();
        await rig.Alerts.Received(1).DeviceExposureChangedAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == rig.DeviceId
            && item.DeviceName == "Hall" && item.Annotation.WarrantsAlert && !item.EndpointNumbersLost), Arg.Any<CancellationToken>());
        seenWhenTold.Should().BeTrue("the model event was committed before the alert was raised");
    }

    [Fact]
    public async Task A_structural_change_on_an_exposed_devices_active_source_reaches_the_bridge()
    {
        var rig = await SeedAsync($"{nameof(A_structural_change_on_an_exposed_devices_active_source_reaches_the_bridge)}-{Guid.NewGuid():N}", exposed: true);

        var before = await rig.MatterRowsAsync();
        await using var db = rig.OpenWatched();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        await rig.Changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Matter)), Arg.Any<CancellationToken>());
        (await rig.MatterRowsAsync()).Should().NotBe(before, "only changed rows wake the bridge");
    }

    [Fact]
    public async Task The_same_change_on_an_inactive_source_records_nothing_and_raises_nothing()
    {
        var rig = await SeedAsync($"{nameof(The_same_change_on_an_inactive_source_records_nothing_and_raises_nothing)}-{Guid.NewGuid():N}",
            exposed: true, twoSources: true);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Other!.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        (await AnnotationOfAsync(db, result.EventId!.Value)).Entries.Should().BeEmpty();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }

    [Fact]
    public async Task The_same_change_on_an_unexposed_device_records_nothing_and_raises_nothing_and_leaves_the_bridge_alone()
    {
        var rig = await SeedAsync($"{nameof(The_same_change_on_an_unexposed_device_records_nothing_and_raises_nothing_and_leaves_the_bridge_alone)}-{Guid.NewGuid():N}", exposed: false);

        var before = await rig.MatterRowsAsync();
        await using var db = rig.OpenWatched();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        (await AnnotationOfAsync(db, result.EventId!.Value)).Entries.Should().BeEmpty();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
        (await rig.MatterRowsAsync()).Should().Be(before);
    }

    [Fact]
    public async Task A_passthrough_change_on_an_unexposed_device_leaves_the_bridge_alone()
    {
        var rig = await SeedAsync($"{nameof(A_passthrough_change_on_an_unexposed_device_leaves_the_bridge_alone)}-{Guid.NewGuid():N}", exposed: false);

        var before = await rig.MatterRowsAsync();
        await using var db = rig.OpenWatched();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.CapabilitiesChanged, Gangs(2, controllable: false), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        (await rig.MatterRowsAsync()).Should().Be(before);
    }

    [Fact]
    public async Task A_controllability_change_reported_as_a_passthrough_reaches_the_bridge_and_raises_no_alert()
    {
        var rig = await SeedAsync($"{nameof(A_controllability_change_reported_as_a_passthrough_reaches_the_bridge_and_raises_no_alert)}-{Guid.NewGuid():N}", exposed: true);

        var before = await rig.MatterRowsAsync();
        await using var db = rig.OpenWatched();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.CapabilitiesChanged, Gangs(2, controllable: false), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        result.EventId.Should().BeNull();
        (await db.DeviceModelEvents.AsNoTracking().CountAsync(item => item.DeviceId == rig.DeviceId)).Should().Be(0);
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
        await rig.Changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Matter)), Arg.Any<CancellationToken>());
        (await rig.MatterRowsAsync()).Should().NotBe(before, "only changed rows wake the bridge");
    }

    [Fact]
    public async Task A_repeated_report_leaves_the_bridge_alone()
    {
        var rig = await SeedAsync($"{nameof(A_repeated_report_leaves_the_bridge_alone)}-{Guid.NewGuid():N}", exposed: true);

        await using (var first = await rig.OpenAsync())
            await rig.Gate(first).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(2), CancellationToken.None);
        var before = await rig.MatterRowsAsync();
        await using var db = rig.OpenWatched();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(2), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await rig.MatterRowsAsync()).Should().Be(before);
        await rig.Changes.DidNotReceive().PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Matter)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removing_the_active_source_of_an_exposed_device_that_keeps_another_records_a_failover_without_an_annotation_or_alert()
    {
        var rig = await SeedAsync($"{nameof(Removing_the_active_source_of_an_exposed_device_that_keeps_another_records_a_failover_without_an_annotation_or_alert)}-{Guid.NewGuid():N}",
            exposed: true, twoSources: true);

        await using var db = await rig.OpenAsync();
        var gate = rig.Gate(db);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await gate.RecordSourceRemovedInTransactionAsync(rig.DeviceId, rig.Active.Id, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var removal = await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.DeviceId == rig.DeviceId && item.Origin == "source-removed");
        removal.Exposure.Should().BeNull("failover is not a model change");
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }

    [Fact]
    public async Task Rehoming_the_active_source_of_an_exposed_device_annotates_the_new_devices_event_and_raises_the_alert_with_the_re_add_sentence()
    {
        var rig = await SeedAsync($"{nameof(Rehoming_the_active_source_of_an_exposed_device_annotates_the_new_devices_event_and_raises_the_alert_with_the_re_add_sentence)}-{Guid.NewGuid():N}",
            exposed: true);
        var light = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, light, CancellationToken.None);

        var targetId = result.Rehome!.TargetDeviceId;
        var annotation = await AnnotationOfAsync(db, result.EventId!.Value);
        annotation.Entries.Where(entry => entry.Change == ExposureChange.ReIdentified).Select(entry => entry.ChannelNumber).Should().BeEquivalentTo([1, 2]);
        await rig.Alerts.Received(1).DeviceExposureChangedAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == targetId
            && item.EndpointNumbersLost && item.Annotation.WarrantsAlert), Arg.Any<CancellationToken>());
        (await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.DeviceId == rig.DeviceId && item.Origin == "source-removed"))
            .Exposure.Should().BeNull("the old device's event carries no annotation");
    }

    [Fact]
    public async Task Rehoming_an_inactive_source_of_an_exposed_merged_device_raises_no_exposure_alert()
    {
        var rig = await SeedAsync($"{nameof(Rehoming_an_inactive_source_of_an_exposed_merged_device_raises_no_exposure_alert)}-{Guid.NewGuid():N}",
            exposed: true, twoSources: true);
        var light = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On")]);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Other!.Id, ModelChangeOrigin.Discovery, light, CancellationToken.None);

        (await AnnotationOfAsync(db, result.EventId!.Value)).Entries.Should().BeEmpty();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }
}

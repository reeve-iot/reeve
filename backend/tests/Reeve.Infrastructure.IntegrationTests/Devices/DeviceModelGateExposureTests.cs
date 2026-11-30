using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using System.Text.Json;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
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
        public RecordingChangeLog ChangeLog { get; } = new();
        public IDeviceModelAlerts Alerts { get; } = Substitute.For<IDeviceModelAlerts>();
        public Guid DeviceId { get; init; }
        public DeviceSource Active { get; init; } = null!;
        public DeviceSource? Other { get; init; }
        public string Name { get; init; } = "";

        public DeviceModelGate Gate(ReeveDbContext db)
        {
            var signal = new DeviceModelJobSignal();
            return GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal,
                new DeviceRehomeAnnouncer(Alerts), new DeviceExposureAnnouncer(Alerts), ChangeLog);
        }

        public Task<ReeveDbContext> OpenAsync() => TestDbContextFactory.CreateAsync(Name, ensureFresh: false, ensureCreated: false);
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
    public async Task A_structural_change_on_an_exposed_devices_active_source_commits_a_bridge_entry_for_the_device()
    {
        var rig = await SeedAsync($"{nameof(A_structural_change_on_an_exposed_devices_active_source_commits_a_bridge_entry_for_the_device)}-{Guid.NewGuid():N}", exposed: true);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeTrue("the bridge learns of the new endpoints from the commit, not from a hint");
    }

    [Fact]
    public async Task The_same_change_on_an_inactive_source_records_nothing_and_raises_and_appends_nothing_for_the_bridge()
    {
        var rig = await SeedAsync($"{nameof(The_same_change_on_an_inactive_source_records_nothing_and_raises_and_appends_nothing_for_the_bridge)}-{Guid.NewGuid():N}",
            exposed: true, twoSources: true);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Other!.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        (await AnnotationOfAsync(db, result.EventId!.Value)).Entries.Should().BeEmpty();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeFalse();
    }

    [Fact]
    public async Task The_same_change_on_an_unexposed_device_records_nothing_and_raises_and_appends_nothing_for_the_bridge()
    {
        var rig = await SeedAsync($"{nameof(The_same_change_on_an_unexposed_device_records_nothing_and_raises_and_appends_nothing_for_the_bridge)}-{Guid.NewGuid():N}", exposed: false);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(1), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Structural);
        (await AnnotationOfAsync(db, result.EventId!.Value)).Entries.Should().BeEmpty();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeFalse("nothing is bridged");
    }

    [Fact]
    public async Task A_passthrough_change_on_an_unexposed_device_commits_no_bridge_entry()
    {
        var rig = await SeedAsync($"{nameof(A_passthrough_change_on_an_unexposed_device_commits_no_bridge_entry)}-{Guid.NewGuid():N}", exposed: false);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.CapabilitiesChanged, Gangs(2, controllable: false), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeFalse("nothing is bridged");
    }

    [Fact]
    public async Task A_controllability_change_reported_as_a_passthrough_commits_a_bridge_entry_and_raises_no_alert()
    {
        var rig = await SeedAsync($"{nameof(A_controllability_change_reported_as_a_passthrough_commits_a_bridge_entry_and_raises_no_alert)}-{Guid.NewGuid():N}", exposed: true);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.CapabilitiesChanged, Gangs(2, controllable: false), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Passthrough);
        result.EventId.Should().BeNull();
        (await db.DeviceModelEvents.AsNoTracking().CountAsync(item => item.DeviceId == rig.DeviceId)).Should().Be(0);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeTrue();
        await rig.Alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }

    [Fact]
    public async Task A_report_that_changes_nothing_commits_no_bridge_entry()
    {
        var rig = await SeedAsync($"{nameof(A_report_that_changes_nothing_commits_no_bridge_entry)}-{Guid.NewGuid():N}", exposed: true);

        await using var db = await rig.OpenAsync();
        var result = await rig.Gate(db).ApplyAsync(rig.Active.Id, ModelChangeOrigin.Discovery, Gangs(2), CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        rig.ChangeLog.Carries("matter_bridge", rig.DeviceId).Should().BeFalse();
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
            && item.EndpointNumbersLost && !item.NotifyBridge && item.Annotation.WarrantsAlert), Arg.Any<CancellationToken>());
        rig.ChangeLog.Carries("matter_bridge", targetId).Should().BeTrue("the exposure moved to the new device");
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

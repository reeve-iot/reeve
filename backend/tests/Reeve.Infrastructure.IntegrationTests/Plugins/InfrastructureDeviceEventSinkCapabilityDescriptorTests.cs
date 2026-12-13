using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Authentication;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkCapabilityDescriptorTests
{
    public InfrastructureDeviceEventSinkCapabilityDescriptorTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task DeviceCapabilitiesChanged_bootstraps_and_saves_channel_source_id_from_labelled_descriptor()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-bootstrap", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;
        var labelled = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels",
            ChannelLabels: null)
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug", true)],
        }]);
        var labelledJson = JsonSerializer.SerializeToDocument(labelled, CapabilityDescriptorSerialization.Options);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, clock.UtcNow, clock.UtcNow,
            typedStateJson: null, capabilityDescriptorJson: labelledJson));
        await db.SaveChangesAsync();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug")],
        }]);
        await sink.DeviceCapabilitiesChangedAsync("outlet-bootstrap", incoming, CancellationToken.None);

        db.ChangeTracker.Clear();
        var persisted = await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        var saved = persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!;
        saved.Capabilities.Single().Channels!.Should().ContainSingle()
            .Which.SourceId.Should().Be("endpoint-7");
        saved.Capabilities.Single().ChannelLabels.Should().ContainSingle()
            .Which.Should().Be(new ChannelLabel(7, "Plug"));
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.SourceId == sourceId)).Should().Be(0);
        (await db.DeviceModelJobs.CountAsync(job => job.DeviceId == deviceId)).Should().Be(0);
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_keeps_stored_channel_id_when_incoming_id_is_null()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-stored-id", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;

        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug")],
        }]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, clock.UtcNow, clock.UtcNow,
            typedStateJson: null, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, null, "Plug")],
        }]);
        await sink.DeviceCapabilitiesChangedAsync("outlet-stored-id", incoming, CancellationToken.None);

        db.ChangeTracker.Clear();
        var persisted = await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        var saved = persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!;
        saved.Capabilities.Single().Channels!.Should().ContainSingle()
            .Which.SourceId.Should().Be("endpoint-7", "stored SourceId must be kept when incoming is null");
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_persists_the_reported_channel_id_on_incoming_mismatch()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-mismatch", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;

        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug")],
        }]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, clock.UtcNow, clock.UtcNow,
            typedStateJson: null, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "other", "Plug")],
        }]);
        await sink.DeviceCapabilitiesChangedAsync("outlet-mismatch", incoming, CancellationToken.None);

        db.ChangeTracker.Clear();
        var persisted = await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        var saved = persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!;
        saved.Capabilities.Single().Channels!.Should().ContainSingle()
            .Which.SourceId.Should().Be("other", "the reported identity after classifying the change");
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_rejects_a_channel_capability_without_records_and_keeps_stored_ids()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-invalid", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(7, "endpoint-7", "Plug")],
        }]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, clock.UtcNow, clock.UtcNow,
            typedStateJson: null, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        var invalid = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")]);
        await sink.DeviceCapabilitiesChangedAsync("outlet-invalid", invalid, CancellationToken.None);

        db.ChangeTracker.Clear();
        var persisted = await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        var saved = persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!;
        saved.Capabilities.Single().Channels!.Single().SourceId.Should().Be("endpoint-7");
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_logs_and_ignores_empty_or_duplicate_channel_labels()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "outlet-bad-labels", "Plug", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;
        var stored = BuildOutletDescriptor();
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, clock.UtcNow, clock.UtcNow,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        var empty = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels", ChannelLabels: [])]);
        var duplicate = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels",
                ChannelLabels: [new ChannelLabel(1, "A"), new ChannelLabel(1, "B")])]);
        await sink.DeviceCapabilitiesChangedAsync("outlet-bad-labels", empty, CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("outlet-bad-labels", duplicate, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var persisted = await db.DeviceCurrentStates.SingleAsync(row => row.DeviceSourceId == sourceId);
        persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)
            .Should().BeEquivalentTo(stored);
        (await db.DeviceModelEvents.CountAsync(row => row.DeviceId == deviceId)).Should().Be(0);
        (await db.DeviceModelJobs.CountAsync(row => row.DeviceId == deviceId)).Should().Be(0);
        await notifier.DidNotReceive().NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unchanged_redeclaration_pushes_the_stored_last_seen_not_the_time_of_the_push()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "outlet-quiet", "Plug", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow, instanceId);
        var sourceId = device.Sources.Single().Id;
        await db.SaveChangesAsync();
        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("outlet-quiet", BuildOutletDescriptor(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var lastHeard = clock.UtcNow.AddHours(-6);
        await db.DeviceCurrentStates.Where(state => state.DeviceSourceId == sourceId)
            .ExecuteUpdateAsync(update => update.SetProperty(state => state.LastSeenAtUtc, lastHeard));
        captured.Clear();
        await sink.DeviceCapabilitiesChangedAsync("outlet-quiet", BuildOutletDescriptor(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        captured.Should().NotBeEmpty();
        captured.Should().NotBeEmpty().And.OnlyContain(push => push.LastSeenAtUtc == lastHeard);
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_upserts_the_per_source_row_when_no_state_exists_and_round_trips()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-1", "Metered Outlet", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var descriptor = BuildOutletDescriptor();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("outlet-1", descriptor, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var device = await LoadWithSourcesAsync(db, deviceId);
        var source = device.Sources.Single();
        source.CurrentState.Should().NotBeNull("the descriptor must upsert a per-source row even with no prior state");
        source.CurrentState!.CapabilityDescriptorJson.Should().NotBeNull();
        source.CurrentState.RawPayloadJson.Should().BeNull("a descriptor-only declaration does not invent a raw payload");
        source.CurrentState.TypedStateJson.Should().BeNull();
        (await db.DeviceCurrentStates.CountAsync()).Should().Be(1);

        var roundTripped = source.CurrentState.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);
        roundTripped.Should().BeEquivalentTo(descriptor, "the persisted descriptor must deserialise back to the built one");

        await notifier.Received(1).NotifyDeviceStateChangedAsync(
            Arg.Is<DeviceStateChangedEvent>(e =>
                e.DeviceId == deviceId
                && e.AvailabilityDescriptor != null
                && e.AvailabilityDescriptor.DeviceType == DeviceType.Outlet
                && e.AvailabilityDescriptor.Capabilities.Count == descriptor.Capabilities.Count),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_projects_onto_the_active_source_device_contract()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-2", "Metered Outlet", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        var user = CreateHouseholdMember(db, clock.UtcNow);
        db.SaveChanges();

        var descriptor = BuildOutletDescriptor();

        await using (var sink = CreateSink(provider, instanceId, clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync("outlet-2", descriptor, CancellationToken.None);
        }

        db.ChangeTracker.Clear();
        var service = CreateDeviceService(db, clock);
        var detail = await service.GetTypedDeviceAsync(user.Id, deviceId);

        detail.AvailabilityDescriptor.Should().NotBeNull("the device contract must surface the active source's descriptor");
        detail.AvailabilityDescriptor!.DeviceType.Should().Be(DeviceType.Outlet);
        detail.AvailabilityDescriptor.Capabilities.Should().BeEquivalentTo(descriptor.Capabilities);
        detail.Capabilities.Should().NotBeNull();
    }

    [Fact]
    public async Task DeviceCapabilitiesChanged_re_declaration_replaces_the_descriptor_wholesale()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "climate-1", "Hallway TRV", "Climate", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var withoutSchedule = CanonicalAvailability.For(DeviceType.Climate)
            .Number("climate.targetTemperature", controllable: true)
            .Enum("climate.preset", controllable: true, ["comfort", "eco"])
            .Build();
        var withSchedule = CanonicalAvailability.For(DeviceType.Climate)
            .Number("climate.targetTemperature", controllable: true)
            .Enum("climate.preset", controllable: true, ["comfort", "eco"])
            .Text("climate.workdaysSchedule", controllable: true)
            .Build();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("climate-1", withoutSchedule, CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("climate-1", withSchedule, CancellationToken.None);

        db.ChangeTracker.Clear();
        var device = await LoadWithSourcesAsync(db, deviceId);
        var stored = device.Sources.Single().CurrentState!.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);
        stored!.Capabilities.Should().HaveCount(3, "the re-declaration replaces the descriptor wholesale (now includes the schedule)");
        stored.Capabilities.Should().Contain(c => c.Key == "climate.workdaysSchedule");
        (await db.DeviceCurrentStates.CountAsync()).Should().Be(1, "re-declaration updates the same per-source row");
    }

    [Fact]
    public async Task Re_declaration_persists_the_raw_driver_label_but_pushes_the_per_gang_override()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "outlet-ovr", "Metered Outlet", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 0, "Kitchen Plug"));
        db.SaveChanges();

        var descriptor = BuildTwoGangOutletDescriptor();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("outlet-ovr", descriptor, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var device = await LoadWithSourcesAsync(db, deviceId);
        var stored = device.Sources.Single().CurrentState!.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);
        var storedLabels = ChannelLabelsOf(stored!, "outlet.channels");
        storedLabels.Single(l => l.Index == 0).Label.Should().Be("Left",
            "the persisted CapabilityDescriptorJson must stay the RAW driver descriptor (override must NOT be written)");
        storedLabels.Single(l => l.Index == 1).Label.Should().Be("Right");

        var push = captured.Should().ContainSingle(e => e.DeviceId == deviceId && e.AvailabilityDescriptor != null).Subject;
        var pushedLabels = ChannelLabelsOf(push.AvailabilityDescriptor!, "outlet.channels");
        pushedLabels.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug",
            "the outbound descriptor must carry the operator's per-gang friendly name");
        pushedLabels.Single(l => l.Index == 1).Label.Should().Be("Right",
            "an un-overridden gang keeps the driver label");
    }

    [Fact]
    public async Task Discovered_camera_declares_exactly_the_capabilities_the_driver_reported()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(
                "camera-1", "Driveway Camera", "driveway_camera",
                StreamState: new DiscoveredEnumFeature(
                    "stream_state", "Stream state", IsControllable: false, ["idle", "streaming", "unavailable"]),
                Motion: new DiscoveredToggleFeature("motion", "Motion", IsControllable: false),
                Recording: new DiscoveredToggleFeature("recording", "Recording", IsControllable: true)),
            CancellationToken.None);

        db.ChangeTracker.Clear();
        var device = await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync();
        var stored = device.Sources.Single().CurrentState!.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);

        device.DeviceType.Should().Be("Camera",
            "a discovered camera must persist as a camera, not as an unclassified device");

        stored.Should().NotBeNull("discovery of a camera must produce a canonical availability descriptor");
        stored!.DeviceType.Should().Be(DeviceType.Camera);
        stored.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            ["camera.streamState", "camera.motion", "camera.recording"],
            "an undeclared optional camera capability must never appear in the per-instance descriptor");

        stored.Capabilities.Single(c => c.Key == "camera.recording").Controllable.Should().BeTrue();
        stored.Capabilities.Single(c => c.Key == "camera.motion").Controllable.Should().BeFalse(
            "motion is reported telemetry, not a control");
        stored.Capabilities.Single(c => c.Key == "camera.streamState").AllowedTokens.Should().BeEquivalentTo(
            ["idle", "streaming", "unavailable"],
            "the Enum tokens are the driver's set narrowed against the canonical catalog");
    }

    [Fact]
    public async Task Discovered_camera_status_light_brightness_is_declared_as_a_narrowed_enum()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(
                "camera-1", "Driveway Camera", "driveway_camera",
                StatusLight: new DiscoveredToggleFeature("status_light", "Status light", IsControllable: true),
                StatusLightBrightness: new DiscoveredEnumFeature(
                    "status_light_brightness", "Status light brightness", IsControllable: true,
                    ["auto", "low", "high"])),
            CancellationToken.None);

        db.ChangeTracker.Clear();
        var device = await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync();
        var stored = device.Sources.Single().CurrentState!.CapabilityDescriptorJson!
            .Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options);

        var brightness = stored!.Capabilities.Single(c => c.Key == "camera.statusLightBrightness");
        brightness.Kind.Should().Be(CapabilityKind.Enum);
        brightness.Controllable.Should().BeTrue();
        brightness.AllowedTokens.Should().BeEquivalentTo(
            ["auto", "low", "high"],
            "a driver may narrow the canonical four-token set; it may not widen it");
    }

    [Fact]
    public async Task State_push_from_a_non_active_source_carries_that_source_s_own_descriptor_and_values()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (deviceId, activeSourceId, standbySourceId) =
            SeedTwoSourceDevice(db, instanceId, "Light", "light-active", "light-standby", clock.UtcNow);

        var activeDescriptor = CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true, min: 0, max: 100)
            .Number("light.colorTemperature", controllable: true, min: 2000, max: 6500)
            .Build();
        var standbyDescriptor = CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("light-active", activeDescriptor, CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("light-standby", standbyDescriptor, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        captured.Clear();

        await sink.DeviceStateChangedAsync(
            "light-standby",
            new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "light-standby", "Standby Relay", Online: true, clock.UtcNow, IsOn: true),
            """{"state":"ON"}""",
            CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var push = captured.Should().ContainSingle(e => e.DeviceId == deviceId).Subject;
        push.DeviceSourceId.Should().Be(standbySourceId, "the frame was produced by the standby source");
        activeSourceId.Should().NotBe(standbySourceId);

        push.AvailabilityDescriptor.Should().NotBeNull();
        push.AvailabilityDescriptor!.Capabilities.Select(c => c.Key).Should().Contain("light.colorTemperature",
            "the positional AvailabilityDescriptor is the ACTIVE source's projection — logical consumers rely on it");
        push.CanonicalState.Should().NotBeNull();
        push.CanonicalState!.Keys.Should().Contain("light.colorTemperature",
            "the positional CanonicalState is keyed off the ACTIVE source's descriptor");

        push.SourceAvailabilityDescriptor.Should().NotBeNull(
            "the event must carry the reporting source's OWN descriptor for the physical view");
        push.SourceAvailabilityDescriptor!.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            ["light.isOn"],
            "the standby source declared on/off ONLY — the active source's colourTemperature must not appear");
        push.SourceCanonicalState.Should().NotBeNull();
        push.SourceCanonicalState!.Keys.Should().BeEquivalentTo(
            ["light.isOn"],
            "the per-source canonical map is keyed off the REPORTING source's descriptor, not the active one");
        push.SourceState.Should().NotBeNull();
        push.SourceState!.Value.GetProperty("state").GetString().Should().Be("ON");
    }

    [Fact]
    public async Task Descriptor_re_declaration_carries_the_reporting_source_s_own_raw_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var pushes = new List<(Guid? SourceId, string? State, string? SourceState)>();
        notifier.NotifyDeviceStateChangedAsync(
                Arg.Do<DeviceStateChangedEvent>(e => pushes.Add((e.DeviceSourceId, e.State?.GetRawText(), e.SourceState?.GetRawText()))),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (_, activeSourceId, standbySourceId) =
            SeedTwoSourceDevice(db, instanceId, "Switch", "switch-active", "switch-standby", clock.UtcNow);

        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceStateChangedAsync("switch-active", """{"state":"ON"}""", CancellationToken.None);
        await sink.DeviceStateChangedAsync("switch-standby", """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        pushes.Clear();

        await sink.DeviceCapabilitiesChangedAsync(
            "switch-standby",
            CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true,
                [new ChannelDeclaration(0, null, "Default")])
            .Build(),
            CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var push = pushes.Should().ContainSingle(p => p.SourceId == standbySourceId).Subject;
        activeSourceId.Should().NotBe(standbySourceId);
        push.State.Should().Contain("ON", "the positional State is the ACTIVE source's stored payload — unchanged");
        push.SourceState.Should().Contain("OFF",
            "SourceState must be the REPORTING source's own row, not the active source's");
    }

    [Fact]
    public async Task Re_declaration_from_a_non_active_source_keeps_the_logical_descriptor_of_the_active_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var pushes = new List<(Guid? SourceId, string[] Logical, string[] Source)>();
        notifier.NotifyDeviceStateChangedAsync(
                Arg.Do<DeviceStateChangedEvent>(e => pushes.Add((
                    e.DeviceSourceId,
                    e.AvailabilityDescriptor!.Capabilities.Select(c => c.Key).ToArray(),
                    e.SourceAvailabilityDescriptor!.Capabilities.Select(c => c.Key).ToArray()))),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (_, activeSourceId, standbySourceId) =
            SeedTwoSourceDevice(db, instanceId, "Light", "light-active", "light-standby", clock.UtcNow);

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("light-active", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        pushes.Clear();

        await sink.DeviceCapabilitiesChangedAsync("light-standby", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var standbyPush = pushes.Should().ContainSingle().Subject;
        standbyPush.SourceId.Should().Be(standbySourceId);
        standbyPush.Logical.Should().BeEquivalentTo(["light.isOn", "light.colorTemperature"],
            "the logical descriptor is the active source's, whichever source re-declared");
        standbyPush.Source.Should().BeEquivalentTo(["light.isOn"], "the standby's own view stays in the Source* field");

        pushes.Clear();
        await sink.DeviceCapabilitiesChangedAsync("light-active", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var activePush = pushes.Should().ContainSingle().Subject;
        activePush.SourceId.Should().Be(activeSourceId);
        activePush.Logical.Should().BeEquivalentTo(["light.isOn"],
            "a re-declaration by the active source IS the logical descriptor changing");
    }

    [Fact]
    public async Task State_push_marks_the_capabilities_the_admin_flagged_critical()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "lock-light", "Porch", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        device.SetCriticalCapabilityKeys(["light.isOn"]);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("lock-light", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        captured.Clear();

        await sink.DeviceStateChangedAsync("lock-light",
            new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "lock-light", "Porch", Online: true, clock.UtcNow, IsOn: true, Brightness: 10),
            """{"state":"ON"}""", CancellationToken.None);
        await sink.DeviceStateChangedAsync("lock-light",
            new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "lock-light", "Porch", Online: true, clock.UtcNow.AddSeconds(1), IsOn: false, Brightness: 10),
            """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        captured.Where(e => e.DeviceId == deviceId).Should().HaveCount(2).And.AllSatisfy(push =>
        {
            var capabilities = push.AvailabilityDescriptor!.Capabilities.ToDictionary(c => c.Key);
            capabilities["light.isOn"].IsCritical.Should().BeTrue("the admin flagged it critical");
            capabilities["light.brightness"].IsCritical.Should().BeFalse();
        });
    }

    [Fact]
    public async Task Capability_descriptor_push_uses_the_type_assigned_by_the_model_gate()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        DeviceStateChangedEvent? captured = null;
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(value => captured = value), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "assign-type", "Device", "Unknown", null,
            DeviceAvailability.Online, clock.UtcNow, instanceId);
        await db.SaveChangesAsync();
        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceCapabilitiesChangedAsync("assign-type", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true).Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        captured.Should().NotBeNull();
        captured!.DeviceType.Should().Be("Light");
    }

    [Fact]
    public async Task Discovery_ignores_a_descriptor_with_duplicate_channel_numbers()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        await db.SaveChangesAsync();
        await using var sink = CreateSink(provider, instanceId, clock, notifier);

        await sink.DeviceDiscoveredAsync(new DiscoveredSwitchDevice("bad-duplicate-channels", "Switch", null,
        [new DiscoveredSwitchChannel(0, "A", "a", true), new DiscoveredSwitchChannel(0, "B", "b", true)]), CancellationToken.None);

        (await db.LogicalDevices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_source_recovering_later_in_the_same_batch_is_the_active_source_of_its_own_push()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 9, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        var blockerId = Guid.NewGuid();
        var blockerPushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var pushed = call.Arg<DeviceStateChangedEvent>();
                lock (captured) captured.Add(pushed);
                if (pushed.DeviceId != blockerId) return Task.CompletedTask;
                blockerPushing.TrySetResult();
                return releaseBlocker.Task;
            });
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (deviceId, primarySourceId, _) =
            SeedTwoSourceDevice(db, instanceId, "Light", "light-primary", "light-standby", clock.UtcNow);
        (await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId))
            .RecordSourceHealth(primarySourceId, Reeve.Domain.Entities.SourceHealth.Offline, clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, blockerId, "light-blocker", "Blocker", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("light-primary", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build(), CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("light-standby", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build(), CancellationToken.None);

        lock (captured) captured.Clear();

        await sink.DeviceStateChangedAsync("light-blocker", """{"state":"ON"}""", CancellationToken.None);
        await blockerPushing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await sink.DeviceStateChangedAsync("light-standby",
            new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "light-standby", "Relay", Online: true, clock.UtcNow, IsOn: true),
            """{"state":"ON"}""", CancellationToken.None);
        await sink.DeviceStateChangedAsync("light-primary",
            new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "light-primary", "Bulb", Online: true, clock.UtcNow, IsOn: true, ColorTemperature: 3000),
            """{"state":"ON"}""", CancellationToken.None);
        releaseBlocker.TrySetResult();
        await sink.WaitForSinkFlushAsync();

        var primaryPush = captured.Should()
            .ContainSingle(e => e.DeviceId == deviceId && e.DeviceSourceId == primarySourceId).Subject;
        primaryPush.AvailabilityDescriptor!.Capabilities.Select(c => c.Key).Should().Contain("light.colorTemperature",
            "the primary came back online before its own push was built, so it is the active source again");
    }

    private static (Guid deviceId, Guid activeSourceId, Guid standbySourceId) SeedTwoSourceDevice(
        ReeveDbContext db, Guid instanceId, string deviceType, string primaryExternalId, string secondaryExternalId, DateTimeOffset now)
    {
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, primaryExternalId, $"{deviceType} Device", deviceType, null, DeviceAvailability.Online, now, instanceId);

        var secondarySource = new DeviceSource(instanceId, secondaryExternalId, deviceType, "1.0", now);
        device.AttachSource(secondarySource, now);
        device.RecordSourceHealth(secondarySource.Id, Reeve.Domain.Entities.SourceHealth.Online, now);
        db.SaveChanges();

        var primarySource = device.Sources.Single(s => s.ExternalId == primaryExternalId);
        device.ActiveSourceId.Should().Be(primarySource.Id, "PreferPrimary keeps the priority-0 source active");
        return (deviceId, primarySource.Id, secondarySource.Id);
    }

    private static IReadOnlyList<ChannelLabel> ChannelLabelsOf(CapabilityAvailabilityDescriptor descriptor, string capabilityKey) =>
        descriptor.Capabilities.Single(c => c.Key == capabilityKey).ChannelLabels!;

    private static CapabilityAvailabilityDescriptor BuildTwoGangOutletDescriptor() =>
        CanonicalAvailability.For(DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true,
                [new ChannelDeclaration(0, null, "Left"), new ChannelDeclaration(1, null, "Right")])
            .Build();

    private static CapabilityAvailabilityDescriptor BuildOutletDescriptor() =>
        CanonicalAvailability.For(DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true,
                [new ChannelDeclaration(0, null, "Default")])
            .Number("outlet.power.power", controllable: false)
            .Number("outlet.power.energy", controllable: false, min: 0)
            .Build();

    private static async Task<LogicalDevice> LoadWithSourcesAsync(ReeveDbContext db, Guid deviceId) =>
        await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync(d => d.Id == deviceId);

    private static User CreateHouseholdMember(ReeveDbContext db, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        return user;
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static DeviceService CreateDeviceService(ReeveDbContext db, TestClock clock)
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
        var manager = new PluginInstanceManager(
            registry,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            instanceRows: new TablePluginInstanceRowStore(Substitute.For<IServiceScopeFactory>()),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            poolHostRule: FixedPoolHostRule.Never(), assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance), remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup);


        var deviceAuthz = new AuthorizationService(db, HomeConfigs.Over(db), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        return new DeviceService(
            db,
            clock,
            manager,
            Substitute.For<IDeviceRealtimeNotifier>(),
            TestDomainMetrics.Create(),
            Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(db, Substitute.For<IMemoryCache>(), deviceAuthz, deviceAccessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton<Reeve.Application.Devices.IDeviceRealtimeNotifier, Reeve.Infrastructure.Devices.NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}

using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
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
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.Tests.Shared;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkCapabilityDescriptorTests
{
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
        await notifier.DidNotReceive().NotifyDeviceSourceStateChangedAsync(Arg.Any<DeviceSourceStateChangedEvent>(), Arg.Any<CancellationToken>());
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

        var lastHeard = clock.UtcNow.AddHours(1);
        clock.UtcNow = clock.UtcNow.AddHours(6);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.device_last_reports SET last_seen_at_utc = {lastHeard} WHERE device_source_id = {sourceId}");
        captured.Clear();
        notifier.ClearReceivedCalls();
        await sink.DeviceCapabilitiesChangedAsync("outlet-quiet", BuildOutletDescriptor(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        await notifier.DidNotReceive().NotifyDeviceDefinitionChangedAsync(
            Arg.Any<DeviceDefinitionChangedEvent>(), Arg.Any<CancellationToken>());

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

        await notifier.Received(1).NotifyDeviceDefinitionChangedAsync(
            Arg.Is<DeviceDefinitionChangedEvent>(e =>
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
        var definitions = DeviceDefinitions.Capture(notifier);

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
        await definitions.Should().ContainSingle().Subject.ShouldEqualRestAsync(db, clock);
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
        var captured = DeviceDefinitions.Capture(notifier);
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

        var push = captured.Should().ContainSingle(e => e.DeviceId == deviceId).Subject;
        var pushedLabels = ChannelLabelsOf(push.AvailabilityDescriptor!, "outlet.channels");
        pushedLabels.Single(l => l.Index == 0).Label.Should().Be("Kitchen Plug",
            "the outbound descriptor must carry the operator's per-gang friendly name");
        pushedLabels.Single(l => l.Index == 1).Label.Should().Be("Right",
            "an un-overridden gang keeps the driver label");
        await push.ShouldEqualRestAsync(db, clock);
    }

    [Fact]
    public async Task Discovered_camera_declares_exactly_the_capabilities_the_driver_reported()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);
        var definitions = DeviceDefinitions.Capture(notifier);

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
        await sink.WaitForSinkFlushAsync();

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
        await definitions.Should().ContainSingle().Subject.ShouldEqualRestAsync(db, clock);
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
    public async Task A_report_of_a_backup_source_sends_that_source_and_nothing_about_the_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);

        await world.ReportActiveAsync();
        world.Clock.UtcNow = world.Clock.UtcNow.AddMinutes(1);
        world.Clear();
        await world.ReportBackupAsync();

        world.DeviceMessages.Should().BeEmpty("the device did not change, so nothing about it is sent");
        var message = world.SourceMessages.Should().ContainSingle().Subject;
        message.DeviceId.Should().Be(world.DeviceId);
        message.DeviceSourceId.Should().Be(world.BackupSourceId);
        message.CanonicalState.Should().ContainSingle();
        message.CanonicalState!["light.isOn"]!.Toggle.Should().BeFalse();
        message.State!.Value.GetProperty("state").GetString().Should().Be("OFF");
        message.CapturedAtUtc.Should().Be(world.Clock.UtcNow);
        message.LastSeenAtUtc.Should().Be(world.Clock.UtcNow);
        message.Freshness.Should().Be("fresh");
    }

    [Fact]
    public async Task A_report_of_the_active_source_after_a_backup_report_sends_the_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);

        await world.ReportBackupAsync();
        world.Clock.UtcNow = world.Clock.UtcNow.AddMinutes(1);
        world.Clear();
        await world.ReportActiveAsync();

        world.SourceMessages.Should().BeEmpty();
        var message = world.DeviceMessages.Should().ContainSingle().Subject;
        message.DeviceSourceId.Should().Be(world.ActiveSourceId);
        message.CanonicalState!["light.isOn"]!.Toggle.Should().BeTrue();
        message.CanonicalState["light.brightness"]!.Number.Should().Be(80);
        message.CanonicalState["light.colorTemperature"]!.Number.Should().Be(4000);
        message.CapturedAtUtc.Should().Be(world.Clock.UtcNow);
        message.LastSeenAtUtc.Should().Be(world.Clock.UtcNow);
        message.Silent.Should().BeFalse();
    }

    [Fact]
    public async Task A_backup_report_sends_no_device_values_while_the_active_source_has_none()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);
        world.Clear();

        await world.ReportBackupAsync();

        world.DeviceMessages.Should().BeEmpty();
        world.SourceMessages.Should().ContainSingle().Which.DeviceSourceId.Should().Be(world.BackupSourceId);
    }

    [Fact]
    public async Task A_re_declaration_of_a_backup_source_sends_that_source_with_the_time_of_its_report()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);
        await world.ReportActiveAsync();
        await world.ReportBackupAsync();
        var reportedAt = world.Clock.UtcNow;
        world.Clock.UtcNow = reportedAt.AddMinutes(10);
        world.Clear();

        await world.DeclareBackupAsync();

        world.DeviceMessages.Should().BeEmpty();
        var message = world.SourceMessages.Should().ContainSingle().Subject;
        message.DeviceSourceId.Should().Be(world.BackupSourceId);
        message.State!.Value.GetProperty("state").GetString().Should().Be("OFF");
        message.CanonicalState!["light.isOn"]!.Toggle.Should().BeFalse();
        message.CapturedAtUtc.Should().Be(reportedAt);
        message.LastSeenAtUtc.Should().Be(reportedAt);
    }

    [Fact]
    public async Task A_re_declaration_of_the_active_source_sends_the_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);
        await world.ReportActiveAsync();
        var activeReportedAt = world.Clock.UtcNow;
        world.Clock.UtcNow = activeReportedAt.AddMinutes(1);
        await world.ReportBackupAsync();
        world.Clear();

        await world.DeclareActiveAsync();

        world.SourceMessages.Should().BeEmpty();
        var message = world.DeviceMessages.Should().ContainSingle().Subject;
        message.DeviceSourceId.Should().Be(world.ActiveSourceId);
        message.CanonicalState!["light.isOn"]!.Toggle.Should().BeTrue();
        message.CanonicalState["light.brightness"]!.Number.Should().Be(80);
        message.State!.Value.GetProperty("state").GetString().Should().Be("ON");
        message.LastSeenAtUtc.Should().Be(activeReportedAt);
    }

    [Fact]
    public async Task A_re_declaration_of_an_offline_backup_reads_offline_while_the_device_is_online()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await using var world = await LampWorld.CreateAsync(db);
        await world.ReportActiveAsync();
        await world.ReportBackupAsync();
        await world.TakeBackupOfflineAsync();
        world.Clear();

        await world.DeclareBackupAsync();

        world.DeviceMessages.Should().BeEmpty();
        world.SourceMessages.Should().ContainSingle().Which.Freshness.Should().Be("offline");
    }

    [Fact]
    public async Task Re_declaration_from_a_non_active_source_keeps_the_logical_descriptor_of_the_active_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var definitions = DeviceDefinitions.Capture(notifier);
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
        definitions.Clear();

        await sink.DeviceCapabilitiesChangedAsync("light-standby", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var standby = definitions.Should().ContainSingle().Subject;
        KeysOf(standby.AvailabilityDescriptor).Should().BeEquivalentTo(["light.isOn", "light.colorTemperature"],
            "the logical descriptor is the active source's, whichever source re-declared");
        KeysOf(standby.Sources.Single(source => source.DeviceSourceId == standbySourceId).AvailabilityDescriptor)
            .Should().BeEquivalentTo(["light.isOn"]);

        definitions.Clear();
        await sink.DeviceCapabilitiesChangedAsync("light-active", CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Build(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var active = definitions.Should().ContainSingle().Subject;
        KeysOf(active.AvailabilityDescriptor).Should().BeEquivalentTo(["light.isOn"],
            "a re-declaration by the active source IS the logical descriptor changing");
        KeysOf(active.Sources.Single(source => source.DeviceSourceId == activeSourceId).AvailabilityDescriptor)
            .Should().BeEquivalentTo(["light.isOn"]);
    }

    [Fact]
    public async Task A_changed_declaration_sends_the_definition_before_the_values_and_the_values_carry_none()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<object>();
        notifier.NotifyDeviceDefinitionChangedAsync(Arg.Do<DeviceDefinitionChangedEvent>(sent.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(sent.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "outlet-order", "Plug", "Outlet", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock, notifier);
        await sink.DeviceCapabilitiesChangedAsync("outlet-order", BuildOutletDescriptor(), CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        sent.Select(message => message.GetType())
            .Should().Equal(typeof(DeviceDefinitionChangedEvent), typeof(DeviceStateChangedEvent));
        System.Text.Json.JsonSerializer.Serialize(sent.Last(), System.Text.Json.JsonSerializerOptions.Web)
            .Should().NotContain("availabilityDescriptor").And.NotContain("sourceAvailabilityDescriptor");
    }

    [Fact]
    public async Task The_definition_marks_the_capabilities_the_admin_flagged_critical()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var captured = new List<DeviceStateChangedEvent>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);
        var definitions = DeviceDefinitions.Capture(notifier);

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

        captured.Where(e => e.DeviceId == deviceId).Should().HaveCount(2);
        var capabilities = definitions.Should().ContainSingle(e => e.DeviceId == deviceId).Subject
            .AvailabilityDescriptor!.Capabilities.ToDictionary(c => c.Key);
        capabilities["light.isOn"].IsCritical.Should().BeTrue("the admin flagged it critical");
        capabilities["light.brightness"].IsCritical.Should().BeFalse();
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
        primaryPush.CanonicalState!.Keys.Should().Contain("light.colorTemperature",
            "the primary came back online before its own push was built, so it is the active source again");
    }

    private sealed class LampWorld : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly InfrastructureDeviceEventSink sink;
        private readonly List<DeviceStateChangedEvent> deviceMessages = [];
        private readonly List<DeviceSourceStateChangedEvent> sourceMessages = [];

        private LampWorld(ReeveDbContext db)
        {
            var notifier = Substitute.For<IDeviceRealtimeNotifier>();
            notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(deviceMessages.Add), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            notifier.NotifyDeviceSourceStateChangedAsync(Arg.Do<DeviceSourceStateChangedEvent>(sourceMessages.Add), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            (DeviceId, ActiveSourceId, BackupSourceId) =
                SeedTwoSourceDevice(db, instanceId, "Light", "lamp-active", "lamp-backup", Clock.UtcNow);
            provider = CreateProvider(db, Clock, notifier);
            sink = CreateSink(provider, instanceId, Clock, notifier);
        }

        public TestClock Clock { get; } = new(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));

        public Guid DeviceId { get; }

        public Guid ActiveSourceId { get; }

        public Guid BackupSourceId { get; }

        public IReadOnlyList<DeviceStateChangedEvent> DeviceMessages => deviceMessages;

        public IReadOnlyList<DeviceSourceStateChangedEvent> SourceMessages => sourceMessages;

        public static async Task<LampWorld> CreateAsync(ReeveDbContext db)
        {
            var world = new LampWorld(db);
            await world.DeclareActiveAsync();
            await world.DeclareBackupAsync();
            return world;
        }

        public void Clear()
        {
            deviceMessages.Clear();
            sourceMessages.Clear();
        }

        public async Task DeclareActiveAsync()
        {
            await sink.DeviceCapabilitiesChangedAsync("lamp-active", CanonicalAvailability.For(DeviceType.Light)
                .Toggle("light.isOn", controllable: true)
                .Number("light.brightness", controllable: true, min: 0, max: 100)
                .Number("light.colorTemperature", controllable: true, min: 2000, max: 6500)
                .Build(), CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public async Task DeclareBackupAsync()
        {
            await sink.DeviceCapabilitiesChangedAsync("lamp-backup", CanonicalAvailability.For(DeviceType.Light)
                .Toggle("light.isOn", controllable: true)
                .Build(), CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public async Task ReportActiveAsync()
        {
            await sink.DeviceStateChangedAsync(
                "lamp-active",
                new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "lamp-active", "Bulb", Online: true, Clock.UtcNow,
                    IsOn: true, Brightness: 80, ColorTemperature: 4000),
                """{"state":"ON"}""",
                CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public async Task ReportBackupAsync()
        {
            await sink.DeviceStateChangedAsync(
                "lamp-backup",
                new Reeve.Contracts.Devices.Canonical.LightDevice(Guid.NewGuid(), "lamp-backup", "Relay", Online: true, Clock.UtcNow, IsOn: false),
                """{"state":"OFF"}""",
                CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public async Task TakeBackupOfflineAsync()
        {
            await sink.DeviceAvailabilityChangedAsync("lamp-backup", false, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await sink.DisposeAsync();
            await provider.DisposeAsync();
        }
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

    private static string[] KeysOf(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor!.Capabilities.Select(c => c.Key).ToArray();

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
        var manager = TestPluginInstanceManagers.Build();

        var deviceAuthz = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        return new DeviceService(
            db,
            clock,
            manager,
            Substitute.For<IDeviceRealtimeNotifier>(),
            TestDomainMetrics.Create(),
            TestCommandLogs.For(db),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(db, deviceAuthz, deviceAccessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(db));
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
        services.AddSingleton(clock.AsTimeProvider());
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddSingleton<TelemetryLastValues>();
        return services.BuildServiceProvider();
    }
}

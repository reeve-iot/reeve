using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateTests
{
    [Fact]
    public async Task Source_attach_and_removal_record_events_and_raise_their_changes_in_their_transaction()
    {
        var name = $"{nameof(Source_attach_and_removal_record_events_and_raise_their_changes_in_their_transaction)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.state", CapabilityKind.Toggle, false, "State")]);
        Guid attachedSourceId;
        Guid removedSourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var attached = new Reeve.Domain.Entities.DeviceSource(pluginId, "attached", "Light", null, DateTimeOffset.UtcNow);
            var removed = new Reeve.Domain.Entities.DeviceSource(pluginId, "removed", "Light", null, DateTimeOffset.UtcNow);
            attachedSourceId = attached.Id;
            removedSourceId = removed.Id;
            var device = new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, attached, DateTimeOffset.UtcNow);
            device.AttachSource(removed, DateTimeOffset.UtcNow);
            seed.LogicalDevices.Add(device);
            foreach (var sourceId in new[] { attachedSourceId, removedSourceId })
                seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor,
                        Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await gate.RecordSourceAttachedInTransactionAsync(deviceId, attachedSourceId, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await gate.RecordSourceRemovedInTransactionAsync(deviceId, removedSourceId, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var events = await db.DeviceModelEvents.AsNoTracking().Where(item => item.DeviceId == deviceId).OrderBy(item => item.Origin).ToListAsync();
        events.Should().ContainSingle(item => item.Origin == "source-attached" && item.SourceId == attachedSourceId && item.Classification == "Additive");
        events.Should().ContainSingle(item => item.Origin == "source-removed" && item.SourceId == removedSourceId && item.Classification == "Breaking");
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().HaveCount(2).And.OnlyContain(change => change.Cause is ModelChangeCause.Structural);
    }

    [Fact]
    public async Task Source_events_are_stamped_from_the_provided_clock()
    {
        var name = $"{nameof(Source_events_are_stamped_from_the_provided_clock)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.state", CapabilityKind.Toggle, false, "State")]);
        var fixedNow = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, "clocked", "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, new DeviceRehomeAnnouncer(alerts),
            new DeviceExposureAnnouncer(alerts), time: new Microsoft.Extensions.Time.Testing.FakeTimeProvider(fixedNow));
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await gate.RecordSourceAttachedInTransactionAsync(deviceId, sourceId, CancellationToken.None);
            await gate.RecordSourceRemovedInTransactionAsync(deviceId, sourceId, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var events = await db.DeviceModelEvents.AsNoTracking().Where(item => item.DeviceId == deviceId).ToListAsync();
        events.Should().HaveCount(2).And.OnlyContain(item => item.CreatedAtUtc == fixedNow);
    }

    [Fact]
    public async Task A_persisted_descriptor_stamps_the_row_last_seen_from_the_provided_clock()
    {
        var name = $"{nameof(A_persisted_descriptor_stamps_the_row_last_seen_from_the_provided_clock)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var old = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.new", CapabilityKind.Toggle, false, "New")]);
        var fixedNow = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(old,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, new DeviceRehomeAnnouncer(alerts),
            new DeviceExposureAnnouncer(alerts), time: new Microsoft.Extensions.Time.Testing.FakeTimeProvider(fixedNow));

        await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, incoming, CancellationToken.None);

        (await db.DeviceCurrentStates.AsNoTracking().SingleAsync(state => state.DeviceSourceId == sourceId)).LastSeenAtUtc.Should().Be(fixedNow);
    }

    [Fact]
    public async Task Redescribe_apply_commits_model_event_with_the_job_transition()
    {
        var name = $"{nameof(Redescribe_apply_commits_model_event_with_the_job_transition)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var old = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.new", CapabilityKind.Toggle, false, "New")]);
        Guid sourceId;
        var jobId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(old,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            seed.DeviceModelJobs.Add(new Reeve.Domain.Entities.DeviceModelJob(jobId,
                Reeve.Domain.Entities.DeviceModelJobKinds.Redescribe, sourceId, deviceId, "{}", Guid.NewGuid(), null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var applied = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyRedescribeAsync(sourceId, incoming, jobId, CancellationToken.None);

        applied.EventId.Should().NotBeNull();
        var job = await db.DeviceModelJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        job.State.Should().Be(Reeve.Domain.Entities.DeviceModelJobStates.Applied);
        job.ModelEventId.Should().Be(applied.EventId);
        (await db.DeviceModelEvents.CountAsync(item => item.Id == applied.EventId)).Should().Be(1);
    }

    [Fact]
    public async Task Redescribe_apply_keeps_a_prior_terminal_job_state_and_still_commits_the_descriptor()
    {
        var name = $"{nameof(Redescribe_apply_keeps_a_prior_terminal_job_state_and_still_commits_the_descriptor)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var old = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.new", CapabilityKind.Toggle, false, "New")]);
        Guid sourceId;
        var jobId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(old,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            seed.DeviceModelJobs.Add(new Reeve.Domain.Entities.DeviceModelJob(jobId,
                Reeve.Domain.Entities.DeviceModelJobKinds.Redescribe, sourceId, deviceId, "{}", Guid.NewGuid(), null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2)));
            await seed.SaveChangesAsync();
        }
        await using (var terminal = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var store = new EfDeviceModelJobStore(terminal, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
            (await store.TryCompleteRedescribeAsync(jobId, Reeve.Domain.Entities.DeviceModelJobStates.Failed,
                "timeout", null, CancellationToken.None)).Should().BeTrue();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var applied = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyRedescribeAsync(sourceId, incoming, jobId, CancellationToken.None);

        applied.EventId.Should().NotBeNull();
        (await db.DeviceModelJobs.AsNoTracking().Where(item => item.Id == jobId).Select(item => item.State).SingleAsync())
            .Should().Be(Reeve.Domain.Entities.DeviceModelJobStates.Failed);
        (await db.DeviceModelEvents.CountAsync(item => item.Id == applied.EventId)).Should().Be(1);
    }

    [Fact]
    public async Task Apply_reads_the_committed_descriptor_after_lock_even_when_its_context_tracked_an_older_value()
    {
        var name = $"{nameof(Apply_reads_the_committed_descriptor_after_lock_even_when_its_context_tracked_an_older_value)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var sourceId = Guid.Empty;
        var deviceId = Guid.NewGuid();
        var oldDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.a", CapabilityKind.Toggle, false, "A")]);
        var middleDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.b", CapabilityKind.Toggle, false, "B")]);
        var latestDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.c", CapabilityKind.Toggle, false, "C")]);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(oldDescriptor,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var staleContext = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        _ = await staleContext.LogicalDevices.Include(device => device.Sources).ThenInclude(source => source.CurrentState)
            .SingleAsync(device => device.Id == deviceId);
        await using (var otherContext = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var otherSignal = Substitute.For<IDeviceModelJobSignal>();
            await GateTestKit.Gate(otherContext, new EfDeviceModelJobStore(otherContext, otherSignal, TimeProvider.System), otherSignal)
                .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, middleDescriptor, CancellationToken.None);
        }
        var signal = Substitute.For<IDeviceModelJobSignal>();
        await GateTestKit.Gate(staleContext, new EfDeviceModelJobStore(staleContext, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, latestDescriptor, CancellationToken.None);

        var events = await staleContext.DeviceModelEvents.AsNoTracking().Where(modelEvent => modelEvent.DeviceId == deviceId)
            .OrderBy(modelEvent => modelEvent.CreatedAtUtc).ToListAsync();
        events.Should().HaveCount(2);
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(events[1].OldDescriptor!),
            System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(middleDescriptor,
                Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options))).Should().BeTrue();
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(events[1].NewDescriptor!),
            System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(latestDescriptor,
                Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options))).Should().BeTrue();
    }

    [Fact]
    public async Task Apply_reads_logical_type_after_lock_instead_of_using_a_tracked_device()
    {
        var name = $"{nameof(Apply_reads_logical_type_after_lock_instead_of_using_a_tracked_device)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, false, "State")]);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Unknown", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Unknown", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var stale = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        _ = await stale.LogicalDevices.SingleAsync(device => device.Id == deviceId);
        await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            await other.LogicalDevices.Where(device => device.Id == deviceId)
                .ExecuteUpdateAsync(update => update.SetProperty(device => device.DeviceType, "Switch"));

        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(stale, new EfDeviceModelJobStore(stale, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await stale.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == deviceId)).Should().Be(0);
        (await ModelChangeRows.OfAsync(stale, deviceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Source_removal_reads_descriptor_after_lock_even_when_its_context_tracked_an_older_value()
    {
        var name = $"{nameof(Source_removal_reads_descriptor_after_lock_even_when_its_context_tracked_an_older_value)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var oldDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var currentDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.current", CapabilityKind.Toggle, false, "Current")]);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(oldDescriptor, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var stale = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        _ = await stale.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        await using (var other = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var state = await other.DeviceCurrentStates.SingleAsync(row => row.DeviceSourceId == sourceId);
            state.UpdateCapabilityDescriptor(JsonSerializer.SerializeToDocument(currentDescriptor, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options), DateTimeOffset.UtcNow);
            await other.SaveChangesAsync();
        }
        var signal = Substitute.For<IDeviceModelJobSignal>();
        await using (var transaction = await stale.Database.BeginTransactionAsync())
        {
            await GateTestKit.Gate(stale, new EfDeviceModelJobStore(stale, signal, TimeProvider.System), signal)
                .RecordSourceRemovedInTransactionAsync(deviceId, sourceId, CancellationToken.None);
            await stale.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        var recorded = await stale.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.DeviceId == deviceId);
        JsonElement.Parse(recorded.OldDescriptor!).GetProperty("capabilities")[0].GetProperty("key").GetString()
            .Should().Be("light.current");
    }


    [Fact]
    public async Task Two_contexts_reporting_the_same_change_write_one_event()
    {
        var name = $"{nameof(Two_contexts_reporting_the_same_change_write_one_event)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var sourceId = Guid.Empty;
        var deviceId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            await seed.SaveChangesAsync();
        }

        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, false, "On")]);
        await using var firstDb = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await using var secondDb = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var firstSignal = Substitute.For<IDeviceModelJobSignal>();
        var secondSignal = Substitute.For<IDeviceModelJobSignal>();
        var results = await Task.WhenAll(
            GateTestKit.Gate(firstDb, new EfDeviceModelJobStore(firstDb, firstSignal, TimeProvider.System), firstSignal)
                .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None),
            GateTestKit.Gate(secondDb, new EfDeviceModelJobStore(secondDb, secondSignal, TimeProvider.System), secondSignal)
                .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None));

        results.Count(result => result.EventId is not null).Should().Be(1);
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.DeviceModelEvents.CountAsync(e => e.DeviceId == deviceId)).Should().Be(1);
        (await ModelChangeRows.OfAsync(verify, deviceId)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Runtime_capability_delta_raises_changed_keys_without_event_and_equal_report_is_write_free()
    {
        var name = $"{nameof(Runtime_capability_delta_raises_changed_keys_without_event_and_equal_report_is_write_free)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var sourceId = Guid.Empty;
        var deviceId = Guid.NewGuid();
        var initial = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.level", CapabilityKind.Number, false, "Level"),
                new CapabilityAvailability("light.mode", CapabilityKind.Enum, false, "Mode", ["auto"])]);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(initial,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var seeded = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var announced = new AnnouncedChanges();
        await using var db = new ReeveDbContext(
            TestContextOptions.Watched(seeded.Database.GetConnectionString(), announced).Options);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var changed = initial with { Capabilities = [initial.Capabilities[0] with { Controllable = true }, initial.Capabilities[1]] };
        var laterChange = changed with
        {
            Capabilities = [changed.Capabilities[0], changed.Capabilities[1] with { Label = "Operating mode" }],
        };
        var applied = await gate.ApplyAsync(sourceId, ModelChangeOrigin.CapabilitiesChanged, changed, CancellationToken.None);
        var afterApplied = announced.Take();
        var merged = await gate.ApplyAsync(sourceId, ModelChangeOrigin.CapabilitiesChanged, laterChange, CancellationToken.None);
        announced.Take();
        var unchanged = await gate.ApplyAsync(sourceId, ModelChangeOrigin.CapabilitiesChanged, laterChange, CancellationToken.None);

        afterApplied.Should().Contain([new Change(ChangeKind.Device, deviceId), new Change(ChangeKind.DeviceSource, sourceId)]);
        announced.Take().Should().BeEmpty();
        applied.Kind.Should().Be(ModelChangePathKind.Passthrough);
        merged.Kind.Should().Be(ModelChangePathKind.Passthrough);
        unchanged.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == deviceId)).Should().Be(0);
        var changes = await ModelChangeRows.OfAsync(db, deviceId);
        changes.Select(change => change.Cause).Should().AllBeOfType<ModelChangeCause.Passthrough>()
            .Which.SelectMany(cause => cause.ChangedKeys!).Should().Equal("light.level", "light.mode");
    }

    [Fact]
    public async Task Adopted_channel_identity_persists_without_event_or_raise()
    {
        var name = $"{nameof(Adopted_channel_identity_persists_without_event_or_raise)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var sourceId = Guid.Empty;
        var deviceId = Guid.NewGuid();
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, null, "Main")],
            }]);
        var incoming = stored with
        {
            Capabilities = [stored.Capabilities.Single() with
            {
                Channels = [new ChannelDeclaration(0, "main", "Main")],
            }],
        };
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(stored,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.CapabilitiesChanged, incoming, CancellationToken.None);

        result.Kind.Should().Be(ModelChangePathKind.PersistOnly);
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == deviceId)).Should().Be(0);
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().BeEmpty();
        var persisted = await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        persisted.CapabilityDescriptorJson!.RootElement.GetProperty("capabilities")[0].GetProperty("channels")[0]
            .GetProperty("sourceId").GetString().Should().Be("main");
    }

    [Fact]
    public async Task A_failed_raise_rolls_back_the_descriptor_and_event()
    {
        var name = $"{nameof(A_failed_raise_rolls_back_the_descriptor_and_event)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var sourceId = Guid.Empty;
        var deviceId = Guid.NewGuid();
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.a", CapabilityKind.Toggle, false, "A")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.b", CapabilityKind.Toggle, false, "B")]);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(stored,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using (var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var signal = Substitute.For<IDeviceModelJobSignal>();
            var act = () => GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, new FailingEvents())
                .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, incoming, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("raise failed");
        }

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var persisted = await verify.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId);
        persisted.CapabilityDescriptorJson!.Deserialize<CapabilityAvailabilityDescriptor>(
            Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options).Should().BeEquivalentTo(stored);
        (await verify.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == deviceId)).Should().Be(0);
        (await ModelChangeRows.OfAsync(verify, deviceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Unknown_type_is_assigned_in_place_and_concrete_disagreement_is_rehomed()
    {
        var name = $"{nameof(Unknown_type_is_assigned_in_place_and_concrete_disagreement_is_rehomed)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var unknownDeviceId = Guid.NewGuid();
        var disagreementDeviceId = Guid.NewGuid();
        var unknownSourceId = Guid.Empty;
        var disagreementSourceId = Guid.Empty;
        var storedSwitch = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, false, "State")]);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var unknownSource = new Reeve.Domain.Entities.DeviceSource(pluginId, "unknown", "Unknown", null, DateTimeOffset.UtcNow);
            var disagreementSource = new Reeve.Domain.Entities.DeviceSource(pluginId, "disagreement", "Switch", null, DateTimeOffset.UtcNow);
            unknownSourceId = unknownSource.Id;
            disagreementSourceId = disagreementSource.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(unknownDeviceId, "Unknown", "Unknown", null, unknownSource, DateTimeOffset.UtcNow));
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(disagreementDeviceId, "Switch", "Disagreement", null, disagreementSource, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(disagreementSourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: System.Text.Json.JsonSerializer.SerializeToDocument(storedSwitch,
                    Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var assigned = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, false, "State")]);
        (await gate.ApplyAsync(unknownSourceId, ModelChangeOrigin.Discovery, assigned, CancellationToken.None)).Kind.Should().Be(ModelChangePathKind.Structural);
        (await gate.ApplyAsync(unknownSourceId, ModelChangeOrigin.Discovery, assigned, CancellationToken.None)).Kind.Should().Be(ModelChangePathKind.Unchanged);

        var disagreement = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.state", CapabilityKind.Toggle, false, "State")]);
        var moved = await gate.ApplyAsync(disagreementSourceId, ModelChangeOrigin.Discovery, disagreement, CancellationToken.None);
        moved.Kind.Should().Be(ModelChangePathKind.Structural);
        moved.Rehome.Should().NotBeNull();
        (await gate.ApplyAsync(disagreementSourceId, ModelChangeOrigin.Discovery, disagreement, CancellationToken.None)).Kind.Should().Be(ModelChangePathKind.Unchanged);

        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == unknownDeviceId)).DeviceType.Should().Be("Switch");
        var retired = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == disagreementDeviceId);
        retired.DeviceType.Should().Be("Switch");
        retired.RetiredAtUtc.Should().NotBeNull();
        retired.ReplacedByDeviceId.Should().Be(moved.Rehome!.TargetDeviceId);
        var disagreementOwnerId = await db.DeviceSources.AsNoTracking().Where(source => source.Id == disagreementSourceId)
            .Select(source => EF.Property<Guid>(source, "LogicalDeviceId")).SingleAsync();
        disagreementOwnerId.Should().Be(moved.Rehome.TargetDeviceId);
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == unknownDeviceId)).Should().Be(1);
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == disagreementDeviceId)).Should().Be(1);
        (await db.DeviceModelEvents.CountAsync(modelEvent => modelEvent.DeviceId == moved.Rehome.TargetDeviceId)).Should().Be(1);
        (await ModelChangeRows.OfAsync(db, unknownDeviceId)).Should().HaveCount(1);
        (await ModelChangeRows.OfAsync(db, disagreementDeviceId)).Should().HaveCount(1);
        (await ModelChangeRows.OfAsync(db, moved.Rehome.TargetDeviceId)).Should().HaveCount(1);
    }

    [Theory]
    [InlineData(ModelChangeOrigin.Discovery)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged)]
    public async Task Rehomed_descriptor_keeps_a_later_breaking_delta(ModelChangeOrigin origin)
    {
        var name = $"{nameof(Rehomed_descriptor_keeps_a_later_breaking_delta)}-{origin}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("light.channels", CapabilityKind.Channel, true, "Channel")
            { Channels = [new ChannelDeclaration(0, "one", "One"), new ChannelDeclaration(1, "two", "Two")] },
             new CapabilityAvailability("switch.extra", CapabilityKind.Toggle, false, "Extra")]);
        var typeChange = stored with { DeviceType = DeviceType.Light };
        var changed = typeChange with { Capabilities = [typeChange.Capabilities[0] with
            { Channels = [new ChannelDeclaration(1, "one", "One"), new ChannelDeclaration(2, "two", "Two")] }] };
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Switch", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Switch", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var first = await gate.ApplyAsync(sourceId, origin, typeChange, CancellationToken.None);
        first.Kind.Should().Be(ModelChangePathKind.Structural);
        var targetId = first.Rehome!.TargetDeviceId;
        var next = await gate.ApplyAsync(sourceId, origin, changed, CancellationToken.None);
        next.Kind.Should().Be(ModelChangePathKind.Structural, "the descriptor on the new device still records channel changes");
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == deviceId)).Should().Be(1);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == targetId)).Should().Be(2);
        (await ModelChangeRows.OfAsync(db, targetId)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Type_flip_A_B_A_B_returns_between_the_same_two_devices()
    {
        var name = $"{nameof(Type_flip_A_B_A_B_returns_between_the_same_two_devices)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.state", CapabilityKind.Toggle, false, "State")]);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Switch", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Switch", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var first = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, stored with { DeviceType = DeviceType.Light }, CancellationToken.None);
        first.Rehome.Should().NotBeNull();
        var otherId = first.Rehome!.TargetDeviceId;
        var second = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, stored with { DeviceType = DeviceType.Switch }, CancellationToken.None);
        second.Rehome!.TargetDeviceId.Should().Be(deviceId);
        var third = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, stored with { DeviceType = DeviceType.Light }, CancellationToken.None);
        third.Rehome!.TargetDeviceId.Should().Be(otherId);
        (await db.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(2);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == deviceId)).Should().Be(3);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == otherId)).Should().Be(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Capabilities_changed_handles_null_baseline_and_structural_change(bool nullBaseline)
    {
        var name = $"{nameof(Capabilities_changed_handles_null_baseline_and_structural_change)}-{nullBaseline}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var before = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability(nullBaseline ? "light.new" : "light.old",
                nullBaseline ? CapabilityKind.Toggle : CapabilityKind.Number, false, "New")]);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            if (!nullBaseline) seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(before, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.CapabilitiesChanged, incoming, CancellationToken.None);
        result.Kind.Should().Be(ModelChangePathKind.Structural);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == deviceId)).Should().Be(1);
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Failover_origin_does_not_create_event_or_job()
    {
        var name = $"{nameof(Failover_origin_does_not_create_event_or_job)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var old = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.old", CapabilityKind.Toggle, false, "Old")]);
        var incoming = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.new", CapabilityKind.Toggle, false, "New")]);
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(old, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.Failover, incoming, CancellationToken.None);
        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == deviceId)).Should().Be(0);
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_persists_descriptor_event_and_job_as_one_apply_and_duplicate_is_unchanged()
    {
        var name = $"{nameof(Discovery_persists_descriptor_event_and_job_as_one_apply_and_duplicate_is_unchanged)}-{Guid.NewGuid():N}";
        Guid deviceId;
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            var pluginId = Guid.NewGuid();
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            deviceId = Guid.NewGuid();
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, false, "On")]);

        var applied = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None);
        var duplicate = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, descriptor, CancellationToken.None);

        applied.Kind.Should().Be(ModelChangePathKind.Structural);
        duplicate.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await db.DeviceModelEvents.CountAsync(e => e.DeviceId == deviceId)).Should().Be(1);
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().ContainSingle().Which.Cause.Should().Be(new ModelChangeCause.Structural(applied.EventId!.Value));
        (await db.DeviceCurrentStates.SingleAsync(s => s.DeviceSourceId == sourceId)).CapabilityDescriptorJson.Should().NotBeNull();
    }

    [Fact]
    public async Task Overlapping_applies_of_one_source_write_one_event()
    {
        var name = $"{nameof(Overlapping_applies_of_one_source_write_one_event)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var stored = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [new("light.a", CapabilityKind.Toggle, false, "A"), new("light.b", CapabilityKind.Toggle, false, "B")]);
        var incoming = stored with { Capabilities = [stored.Capabilities[0]] };
        Guid sourceId;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
            sourceId = source.Id;
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Test", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(stored, CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var barrier = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        await using var tx = await barrier.Database.BeginTransactionAsync();
        await barrier.Database.ExecuteSqlAsync($"SELECT 1 FROM core.device_current_states WHERE device_source_id = {sourceId} FOR UPDATE");

        async Task<DeviceModelGateResult> Apply()
        {
            await using var context = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
            var signal = Substitute.For<IDeviceModelJobSignal>();
            return await GateTestKit.Gate(context, new EfDeviceModelJobStore(context, signal, TimeProvider.System), signal)
                .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, incoming, CancellationToken.None);
        }

        var first = Task.Run(Apply);
        var second = Task.Run(Apply);
        await WaitForWaitersAsync(name, 2);
        await tx.RollbackAsync();
        (await Task.WhenAll(first, second)).Select(result => result.Kind).OrderBy(kind => kind)
            .Should().Equal(ModelChangePathKind.Unchanged, ModelChangePathKind.Structural);
        await using var check = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await check.DeviceModelEvents.CountAsync(row => row.DeviceId == deviceId)).Should().Be(1);
    }

    private static async Task WaitForWaitersAsync(string name, int waiters)
    {
        await using var probe = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var count = await probe.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid " +
                "WHERE NOT l.granted AND a.datname = current_database()").SingleAsync();
            if (count >= waiters) return;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"only {count} waiters");
            await Task.Delay(20);
        }
    }

    private sealed class FailingEvents : Reeve.Infrastructure.BusinessEvents.IBusinessEvents
    {
        public void Raise<TEvent>(Reeve.Infrastructure.Persistence.ReeveDbContext db, TEvent happened)
            where TEvent : class => throw new InvalidOperationException("raise failed");
    }

    private sealed class AnnouncedChanges : IChangeChannel
    {
        private readonly ConcurrentQueue<Change> announced = new();

        public Task PublishAsync(ChangeSet changes, CancellationToken ct)
        {
            foreach (var change in changes.Changes)
            {
                announced.Enqueue(change);
            }

            return Task.CompletedTask;
        }

        public IReadOnlyList<Change> Take()
        {
            var taken = announced.ToArray();
            announced.Clear();
            return taken;
        }
    }
}

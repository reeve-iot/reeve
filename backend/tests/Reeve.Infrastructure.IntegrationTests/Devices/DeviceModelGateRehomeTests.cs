using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.IntegrationTests.Helpers;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateRehomeTests
{
    [Fact]
    public async Task Sole_source_type_change_retires_owner_and_commits_target_model_together()
    {
        var name = $"{nameof(Sole_source_type_change_retires_owner_and_commits_target_model_together)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var sourceId = source.Id;
        var oldDescriptor = Descriptor(DeviceType.Light, "light.state");
        var incoming = Descriptor(DeviceType.Switch, "switch.state");

        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            await seed.SeedUserAsync(userId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Pinned lamp", null, source,
                DateTimeOffset.UtcNow, true));
            seed.DeviceAccessOverrides.Add(new Reeve.Domain.Entities.DeviceAccessOverride(userId, deviceId,
                Reeve.Domain.Entities.DeviceAccessOverrideMode.ViewOnly, DateTimeOffset.UtcNow));
            seed.DeviceAccessTimeWindows.Add(new Reeve.Domain.Entities.DeviceAccessTimeWindow(Guid.NewGuid(), userId,
                deviceId, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(18, 0)));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(oldDescriptor,
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var applied = await gate.ApplyAsync(sourceId, ModelChangeOrigin.Discovery, incoming, CancellationToken.None);

        applied.Rehome.Should().NotBeNull();
        applied.Rehome!.OldRetired.Should().BeTrue();
        var old = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == deviceId);
        old.ReplacedByDeviceId.Should().Be(applied.Rehome.TargetDeviceId);
        old.RehomedSourceId.Should().Be(sourceId);
        var target = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == applied.Rehome.TargetDeviceId);
        target.DeviceType.Should().Be("Switch");
        target.FriendlyName.Should().Be("Pinned lamp");
        target.IsFriendlyNameUserSet.Should().BeTrue();
        (await db.DeviceAccessOverrides.AsNoTracking().SingleAsync(row => row.LogicalDeviceId == target.Id)).Mode
            .Should().Be(Reeve.Domain.Entities.DeviceAccessOverrideMode.ViewOnly);
        var copiedWindow = await db.DeviceAccessTimeWindows.AsNoTracking().SingleAsync(row => row.LogicalDeviceId == target.Id);
        copiedWindow.UserId.Should().Be(userId);
        copiedWindow.DayOfWeek.Should().Be(DayOfWeek.Monday);
        copiedWindow.StartTime.Should().Be(new TimeOnly(8, 0));
        copiedWindow.EndTime.Should().Be(new TimeOnly(18, 0));
        (await db.DeviceSources.AsNoTracking().Where(item => item.Id == sourceId)
            .Select(item => EF.Property<Guid>(item, "LogicalDeviceId")).SingleAsync()).Should().Be(target.Id);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == deviceId)).Should().Be(1);
        (await db.DeviceModelEvents.CountAsync(item => item.DeviceId == target.Id)).Should().Be(1);
        (await db.DeviceModelEvents.SingleAsync(item => item.DeviceId == deviceId)).Origin.Should().Be("source-removed");
        var targetDeltas = JsonSerializer.Deserialize<DescriptorDelta[]>(
            (await db.DeviceModelEvents.SingleAsync(item => item.DeviceId == target.Id)).Deltas,
            CapabilityDescriptorSerialization.Options);
        targetDeltas.Should().Contain(delta => delta.Kind == DescriptorDeltaKind.DeviceTypeChanged);
        (await ModelChangeRows.OfAsync(db, deviceId)).Should().HaveCount(1);
        (await ModelChangeRows.OfAsync(db, target.Id)).Should().HaveCount(1);
        var stored = await db.DeviceCurrentStates.Where(item => item.DeviceSourceId == sourceId)
            .Select(item => item.CapabilityDescriptorJson).SingleAsync();
        stored!.Deserialize<CapabilityAvailabilityDescriptor>(CapabilityDescriptorSerialization.Options)!.DeviceType.Should().Be(DeviceType.Switch);
    }

    [Fact]
    public async Task Merged_owner_keeps_other_sources_and_is_not_retired()
    {
        var name = $"{nameof(Merged_owner_keeps_other_sources_and_is_not_retired)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var changed = new Reeve.Domain.Entities.DeviceSource(pluginId, $"changed-{name}", "Light", null, DateTimeOffset.UtcNow);
        var remaining = new Reeve.Domain.Entities.DeviceSource(pluginId, $"remaining-{name}", "Light", null, DateTimeOffset.UtcNow);
        var oldDescriptor = Descriptor(DeviceType.Light, "light.state");
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var owner = new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Lamp", null, changed, DateTimeOffset.UtcNow);
            owner.AttachSource(remaining, DateTimeOffset.UtcNow.AddTicks(1));
            seed.LogicalDevices.Add(owner);
            foreach (var id in new[] { changed.Id, remaining.Id })
                seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(id, null, DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(oldDescriptor,
                        CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(changed.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        result.Rehome!.OldRetired.Should().BeFalse();
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == deviceId)).RetiredAtUtc.Should().BeNull();
        (await db.DeviceSources.AsNoTracking().Where(source => EF.Property<Guid>(source, "LogicalDeviceId") == deviceId)
            .Select(source => source.Id).ToListAsync()).Should().ContainSingle().Which.Should().Be(remaining.Id);
    }

    [Fact]
    public async Task Capabilities_changed_rehome_hands_capability_rows_to_the_replacement_and_leaves_none_on_the_retired_device()
    {
        var name = $"{nameof(Capabilities_changed_rehome_hands_capability_rows_to_the_replacement_and_leaves_none_on_the_retired_device)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCapabilities.Add(new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), deviceId, "light.state", "Power", true, null));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                    Descriptor(DeviceType.Light, "light.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var applied = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.CapabilitiesChanged, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        applied.Rehome!.OldRetired.Should().BeTrue();
        (await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == deviceId).CountAsync()).Should().Be(0);
        (await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == applied.Rehome.TargetDeviceId)
            .Select(row => row.CapabilityKey).ToListAsync()).Should().BeEquivalentTo(["switch.state"]);
    }

    [Fact]
    public async Task Capabilities_changed_rehome_from_a_merged_owner_gives_the_replacement_rows_and_keeps_the_owners()
    {
        var name = $"{nameof(Capabilities_changed_rehome_from_a_merged_owner_gives_the_replacement_rows_and_keeps_the_owners)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var changed = new Reeve.Domain.Entities.DeviceSource(pluginId, $"changed-{name}", "Light", null, DateTimeOffset.UtcNow);
        var remaining = new Reeve.Domain.Entities.DeviceSource(pluginId, $"remaining-{name}", "Light", null, DateTimeOffset.UtcNow);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var owner = new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Lamp", null, changed, DateTimeOffset.UtcNow);
            owner.AttachSource(remaining, DateTimeOffset.UtcNow.AddTicks(1));
            seed.LogicalDevices.Add(owner);
            seed.DeviceCapabilities.Add(new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), deviceId, "light.state", "Power", true, null));
            foreach (var id in new[] { changed.Id, remaining.Id })
                seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(id, null, DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                        Descriptor(DeviceType.Light, "light.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var applied = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(changed.Id, ModelChangeOrigin.CapabilitiesChanged, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        applied.Rehome!.OldRetired.Should().BeFalse();
        (await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == deviceId)
            .Select(row => row.CapabilityKey).ToListAsync()).Should().BeEquivalentTo(["light.state"]);
        (await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == applied.Rehome.TargetDeviceId)
            .Select(row => row.CapabilityKey).ToListAsync()).Should().BeEquivalentTo(["switch.state"]);
    }

    [Fact]
    public async Task Capabilities_changed_return_moves_the_leaving_devices_rows_with_their_names_and_keeps_the_returns_own()
    {
        var name = $"{nameof(Capabilities_changed_return_moves_the_leaving_devices_rows_with_their_names_and_keeps_the_returns_own)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var returnId = Guid.NewGuid();
        var returnDevice = new Reeve.Domain.Entities.LogicalDevice(returnId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        var leaving = Reeve.Domain.Entities.LogicalDevice.RehomeSource(returnDevice, source.Id, "Switch", null, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddTicks(1)).Target;
        var shared = new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), leaving.Id, "light.state", "Power", true, null);
        shared.SetFriendlyName("Leaving name");
        var extra = new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), leaving.Id, "light.extra", "Extra", true, null);
        extra.SetFriendlyName("Extra name");
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, [
            new CapabilityAvailability("light.state", CapabilityKind.Toggle, true, "Power"),
            new CapabilityAvailability("light.extra", CapabilityKind.Toggle, true, "Extra")]);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.AddRange(returnDevice, leaving);
            seed.DeviceCapabilities.AddRange(
                new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), returnId, "light.state", "Return power", true, null), shared, extra);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                    Descriptor(DeviceType.Switch, "switch.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var applied = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.CapabilitiesChanged, descriptor, CancellationToken.None);

        applied.Rehome!.TargetDeviceId.Should().Be(returnId);
        applied.Rehome.OldRetired.Should().BeTrue();
        (await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == leaving.Id).CountAsync()).Should().Be(0);
        var kept = await db.DeviceCapabilities.AsNoTracking().Where(row => row.LogicalDeviceId == returnId).ToListAsync();
        kept.Select(row => row.CapabilityKey).Should().BeEquivalentTo(["light.state", "light.extra"]);
        kept.Single(row => row.CapabilityKey == "light.extra").FriendlyName.Should().Be("Extra name");
        kept.Single(row => row.CapabilityKey == "light.state").FriendlyName.Should().BeNull();
    }

    [Fact]
    public async Task Returning_source_reuses_its_retired_device_when_current_owner_is_merged()
    {
        var name = $"{nameof(Returning_source_reuses_its_retired_device_when_current_owner_is_merged)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var oldId = Guid.NewGuid();
        var first = new Reeve.Domain.Entities.LogicalDevice(oldId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        var second = Reeve.Domain.Entities.LogicalDevice.RehomeSource(first, source.Id, "Switch", null, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddTicks(1)).Target;
        var remaining = new Reeve.Domain.Entities.DeviceSource(pluginId, $"remaining-{name}", "Switch", null, DateTimeOffset.UtcNow);
        second.AttachSource(remaining, DateTimeOffset.UtcNow.AddTicks(2));
        var descriptor = Descriptor(DeviceType.Switch, "switch.state");
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.AddRange(first, second);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor,
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        result.Rehome.Should().NotBeNull();
        result.Rehome!.TargetCreated.Should().BeFalse();
        result.Rehome.OldRetired.Should().BeFalse();
        result.Rehome.TargetDeviceId.Should().Be(oldId);
        (await db.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(2);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == oldId)).RetiredAtUtc.Should().BeNull();
        (await db.DeviceSources.AsNoTracking().Where(item => EF.Property<Guid>(item, "LogicalDeviceId") == second.Id)
            .Select(item => item.Id).SingleAsync()).Should().Be(remaining.Id);
    }

    [Fact]
    public async Task Deleted_return_target_causes_a_fresh_device_to_be_created()
    {
        var name = $"{nameof(Deleted_return_target_causes_a_fresh_device_to_be_created)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var firstId = Guid.NewGuid();
        var first = new Reeve.Domain.Entities.LogicalDevice(firstId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        var second = Reeve.Domain.Entities.LogicalDevice.RehomeSource(first, source.Id, "Switch", null, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddTicks(1)).Target;
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.AddRange(first, second);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                    Descriptor(DeviceType.Switch, "switch.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        Guid targetId;
        await using (var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            await db.LogicalDevices.Where(device => device.Id == firstId).ExecuteDeleteAsync();
            var signal = Substitute.For<IDeviceModelJobSignal>();
            var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
                .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);
            result.Rehome!.TargetCreated.Should().BeTrue();
            targetId = result.Rehome.TargetDeviceId;
        }
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(2);
        (await verify.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == targetId)).DeviceType.Should().Be("Light");
    }

    [Fact]
    public async Task Multi_hop_flip_returns_to_original_retired_device()
    {
        var name = $"{nameof(Multi_hop_flip_returns_to_original_retired_device)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var firstId = Guid.NewGuid();
        var first = new Reeve.Domain.Entities.LogicalDevice(firstId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(first);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                    Descriptor(DeviceType.Light, "light.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var second = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);
        var third = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Sensor, "sensor.state"), CancellationToken.None);
        var returned = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        returned.Rehome!.TargetDeviceId.Should().Be(firstId);
        (await db.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(3);
        var secondRetired = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == second.Rehome!.TargetDeviceId);
        var thirdRetired = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == third.Rehome!.TargetDeviceId);
        secondRetired.ReplacedByDeviceId.Should().Be(third.Rehome!.TargetDeviceId);
        thirdRetired.ReplacedByDeviceId.Should().Be(firstId);
    }

    [Fact]
    public async Task Retirement_metadata_cannot_be_set_on_an_active_device()
    {
        var name = $"{nameof(Retirement_metadata_cannot_be_set_on_an_active_device)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(name);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var device = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();

        var act = async () => await db.LogicalDevices.Where(row => row.Id == device.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReplacedByDeviceId, Guid.NewGuid()));

        var failure = await act.Should().ThrowAsync<PostgresException>();
        failure.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Failed_commit_leaves_owner_source_and_model_rows_unchanged()
    {
        var name = $"{nameof(Failed_commit_leaves_owner_source_and_model_rows_unchanged)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, DateTimeOffset.UtcNow);
        var descriptor = Descriptor(DeviceType.Light, "light.state");
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(deviceId, "Light", "Lamp", null, source, DateTimeOffset.UtcNow));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor,
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using (var failing = TestDbContextFactory.Create(name, false, false, [new FailCommit()]))
        {
            var signal = Substitute.For<IDeviceModelJobSignal>();
            var gate = GateTestKit.Gate(failing, new EfDeviceModelJobStore(failing, signal, TimeProvider.System), signal);
            var act = () => gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery,
                Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit refused by the test");
        }

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(1);
        (await verify.DeviceSources.AsNoTracking().Where(row => row.Id == source.Id)
            .Select(row => EF.Property<Guid>(row, "LogicalDeviceId")).SingleAsync()).Should().Be(deviceId);
        (await verify.DeviceModelEvents.CountAsync()).Should().Be(0);
        (await verify.DeviceModelJobs.CountAsync()).Should().Be(0);
        (await ModelChangeRows.OfAsync(verify)).Should().BeEmpty();
    }

    [Fact]
    public async Task Rehome_retires_the_owner_even_when_a_sibling_left_after_the_owner_was_tracked()
    {
        var name = $"{nameof(Rehome_retires_the_owner_even_when_a_sibling_left_after_the_owner_was_tracked)}-{Guid.NewGuid():N}";
        var (ownerId, s, t) = await SeedMergedLightAsync(name);

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        _ = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(x => x.CurrentState).SingleAsync(d => d.Id == ownerId);
        await using (var peer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
        {
            var peerSignal = Substitute.For<IDeviceModelJobSignal>();
            await GateTestKit.Gate(peer, new EfDeviceModelJobStore(peer, peerSignal, TimeProvider.System), peerSignal)
                .ApplyAsync(t, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);
        }

        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.DeviceSources.CountAsync(x => EF.Property<Guid>(x, "LogicalDeviceId") == ownerId)).Should().Be(0);
        (await verify.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == ownerId)).RetiredAtUtc
            .Should().NotBeNull("an owner left with no source is retired, never left active and empty");
        result.Rehome!.OldRetired.Should().BeTrue();
    }

    [Fact]
    public async Task Rehome_survives_a_sibling_deleted_after_the_owner_was_tracked()
    {
        var name = $"{nameof(Rehome_survives_a_sibling_deleted_after_the_owner_was_tracked)}-{Guid.NewGuid():N}";
        var (ownerId, s, t) = await SeedMergedLightAsync(name);

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        _ = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(x => x.CurrentState).SingleAsync(d => d.Id == ownerId);
        await using (var peer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            await peer.DeviceSources.Where(x => x.Id == t).ExecuteDeleteAsync();

        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        result.Rehome!.OldRetired.Should().BeTrue();
        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        (await verify.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == ownerId)).RetiredAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Return_picks_the_most_recently_retired_device_when_two_match()
    {
        var name = $"{nameof(Return_picks_the_most_recently_retired_device_when_two_match)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var s = new Reeve.Domain.Entities.DeviceSource(pluginId, $"s-{name}", "Switch", null, now.AddMinutes(-30));
        var current = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Switch", "Now", null, s, now.AddMinutes(-30));
        var older = RetiredLight(pluginId, name, "older", s.Id, now.AddMinutes(-20), now.AddMinutes(-10));
        var newer = RetiredLight(pluginId, name, "newer", s.Id, now.AddMinutes(-19), now.AddMinutes(-5));
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.AddRange(current, older, newer);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(s.Id, null, now, now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Switch, "switch.state"),
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
            foreach (var device in new[] { older, newer })
            {
                await seed.LogicalDevices.Where(row => row.Id == device.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.RehomedSourceId, s.Id)
                        .SetProperty(row => row.ReplacedByDeviceId, current.Id));
            }
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        result.Rehome!.TargetCreated.Should().BeFalse();
        result.Rehome.TargetDeviceId.Should().Be(newer.Id);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == older.Id)).RetiredAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Rehome_commits_when_the_owner_clock_is_ahead_of_this_replica()
    {
        var name = $"{nameof(Rehome_commits_when_the_owner_clock_is_ahead_of_this_replica)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var ahead = DateTimeOffset.UtcNow.AddMinutes(2);
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, ahead);
        var ownerId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(ownerId, "Light", "Lamp", null, source, ahead));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, ahead, ahead,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Light, "light.state"),
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        result.Rehome!.OldRetired.Should().BeTrue();
        (await db.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == ownerId)).RetiredAtUtc.Should().BeOnOrAfter(ahead.AddTicks(-10));
    }

    [Fact]
    public async Task Return_keeps_the_retired_devices_current_name_and_room()
    {
        var name = $"{nameof(Return_keeps_the_retired_devices_current_name_and_room)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var created = DateTimeOffset.UtcNow.AddMinutes(-10);
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, created);
        var first = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, created);
        var second = Reeve.Domain.Entities.LogicalDevice.RehomeSource(first, source.Id, "Switch", null, Guid.NewGuid(), created.AddMinutes(1)).Target;
        first.Rename("Renamed while retired", created.AddMinutes(2));
        first.AssignRoom(roomId, created.AddMinutes(2));
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.SeedRoom(roomId, Guid.NewGuid());
            seed.LogicalDevices.AddRange(first, second);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, created, created,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Switch, "switch.state"),
                    CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        result.Rehome!.TargetDeviceId.Should().Be(first.Id);
        var returned = await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == first.Id);
        returned.FriendlyName.Should().Be("Renamed while retired");
        returned.RoomId.Should().Be(roomId);
        returned.RetiredAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Unknown_owner_takes_the_reported_type_in_place_on_the_device_and_its_source()
    {
        var name = $"{nameof(Unknown_owner_takes_the_reported_type_in_place_on_the_device_and_its_source)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Unknown", null, DateTimeOffset.UtcNow.AddMinutes(-1));
        var ownerId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(ownerId, "Unknown", "Thing", null, source, DateTimeOffset.UtcNow.AddMinutes(-1)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        result.Rehome.Should().BeNull();
        (await db.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(1);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == ownerId)).DeviceType.Should().Be("Switch");
        (await db.DeviceSources.AsNoTracking().SingleAsync(row => row.Id == source.Id)).DeviceType.Should().Be("Switch");
    }

    [Fact]
    public async Task Merged_source_whose_stored_descriptor_already_names_the_new_type_is_still_rehomed()
    {
        var name = $"{nameof(Merged_source_whose_stored_descriptor_already_names_the_new_type_is_still_rehomed)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var created = DateTimeOffset.UtcNow.AddMinutes(-5);
        var s = new Reeve.Domain.Entities.DeviceSource(pluginId, $"s-{name}", "Light", null, created);
        var t = new Reeve.Domain.Entities.DeviceSource(pluginId, $"t-{name}", "Light", null, created);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            var owner = new Reeve.Domain.Entities.LogicalDevice(ownerId, "Light", "Lamp", null, s, created);
            owner.AttachSource(t, created.AddMinutes(1));
            seed.LogicalDevices.Add(owner);
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(s.Id, null, created, created,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Switch, "switch.state"), CapabilityDescriptorSerialization.Options)));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(t.Id, null, created, created,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Light, "light.state"), CapabilityDescriptorSerialization.Options)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        result.Rehome.Should().NotBeNull();
        result.Rehome!.OldRetired.Should().BeFalse();
        (await db.DeviceSources.AsNoTracking().Where(row => row.Id == s.Id)
            .Select(row => EF.Property<Guid>(row, "LogicalDeviceId")).SingleAsync()).Should().Be(result.Rehome.TargetDeviceId);
        (await db.DeviceSources.AsNoTracking().Where(row => row.Id == t.Id)
            .Select(row => EF.Property<Guid>(row, "LogicalDeviceId")).SingleAsync()).Should().Be(ownerId);
    }

    [Fact]
    public async Task Redescribe_that_rehomes_completes_its_job_with_the_target_event()
    {
        var name = $"{nameof(Redescribe_that_rehomes_completes_its_job_with_the_target_event)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var created = DateTimeOffset.UtcNow.AddMinutes(-5);
        var source = new Reeve.Domain.Entities.DeviceSource(pluginId, name, "Light", null, created);
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.Add(new Reeve.Domain.Entities.LogicalDevice(ownerId, "Light", "Lamp", null, source, created));
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(source.Id, null, created, created,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Light, "light.state"), CapabilityDescriptorSerialization.Options)));
            seed.DeviceModelJobs.Add(new Reeve.Domain.Entities.DeviceModelJob(jobId, Reeve.Domain.Entities.DeviceModelJobKinds.Redescribe,
                source.Id, ownerId, "{}", Guid.NewGuid(), null, created, DateTimeOffset.UtcNow.AddMinutes(2)));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyRedescribeAsync(source.Id, Descriptor(DeviceType.Switch, "switch.state"), jobId, CancellationToken.None);

        var job = await db.DeviceModelJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        job.State.Should().Be(Reeve.Domain.Entities.DeviceModelJobStates.Applied);
        job.ModelEventId.Should().Be(result.EventId);
        (await db.DeviceModelEvents.AsNoTracking().SingleAsync(item => item.Id == result.EventId)).DeviceId
            .Should().Be(result.Rehome!.TargetDeviceId);
    }

    [Fact]
    public async Task Return_matches_the_retired_devices_type_whatever_its_stored_case()
    {
        var name = $"{nameof(Return_matches_the_retired_devices_type_whatever_its_stored_case)}-{Guid.NewGuid():N}";
        var (current, retired, s) = await SeedSwitchWithRetiredLightAsync(name, rehomedBySource: true);
        await using (var edit = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false))
            await edit.LogicalDevices.Where(row => row.Id == retired).ExecuteUpdateAsync(update => update.SetProperty(row => row.DeviceType, "light"));

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        result.Rehome!.TargetCreated.Should().BeFalse();
        result.Rehome.TargetDeviceId.Should().Be(retired);
        result.Rehome.OldDeviceId.Should().Be(current);
    }

    [Fact]
    public async Task Return_ignores_a_retired_device_that_a_different_source_left()
    {
        var name = $"{nameof(Return_ignores_a_retired_device_that_a_different_source_left)}-{Guid.NewGuid():N}";
        var (_, retired, s) = await SeedSwitchWithRetiredLightAsync(name, rehomedBySource: false);

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(s, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Light, "light.state"), CancellationToken.None);

        result.Rehome!.TargetCreated.Should().BeTrue();
        result.Rehome.TargetDeviceId.Should().NotBe(retired);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == retired)).RetiredAtUtc.Should().NotBeNull();
    }

    private const string ExposedAs = """{"isExposed": true, "matterBridgeName": "Kitchen plug", "vendorKey": "plugin-owned"}""";

    [Fact]
    public async Task Only_source_rehome_of_an_exposed_outlet_moves_exposure_and_helper_and_leaves_the_meter()
    {
        var name = $"{nameof(Only_source_rehome_of_an_exposed_outlet_moves_exposure_and_helper_and_leaves_the_meter)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, name, "Outlet", null, DateTimeOffset.UtcNow);
        var meterId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var readerId = Guid.Empty;
        await SeedAsync(name, pluginId, DeviceType.Outlet, new LogicalDevice(deviceId, "Outlet", "Kitchen", null, source, DateTimeOffset.UtcNow),
            [source.Id], async seed =>
            {
                seed.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, pluginId, JsonDocument.Parse(ExposedAs), DateTimeOffset.UtcNow));
                var userId = await SeedUserAsync(seed);
                seed.Helpers.Add(new Helper(helperId, HelperType.Boolean, "kettle_on", "Kettle on", "false", "{}", deviceId, userId, DateTimeOffset.UtcNow));
                readerId = seed.AddExpressionHelper(userId, $"jsonPath(${{deviceRaw.{deviceId:N}}}, \"$.v\", \"Boolean\")", DateTimeOffset.UtcNow);
                seed.UtilityMeters.Add(new UtilityMeter(meterId, "Kitchen energy", UtilityType.Electricity, deviceId, "energy", "kWh",
                    MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow));
            });
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var changes = Substitute.For<IChangeChannel>();

        await using var db = WatchedDbContext.Create(name, changes, ensureFresh: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Announcer(alerts), Substitute.For<IDeviceExposureAnnouncer>())
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        var targetId = result.Rehome!.TargetDeviceId;
        var carried = await ExposureAsync(db, targetId);
        carried!.Should().ContainKey("isExposed").WhoseValue.Should().Be("True");
        carried.Should().ContainKey("matterBridgeName").WhoseValue.Should().Be("Kitchen plug");
        carried.Should().NotContainKey("vendorKey", "only the flag and the exported name are inherited");
        var left = await ExposureAsync(db, deviceId);
        left!.Should().NotContainKey("isExposed").And.NotContainKey("matterBridgeName");
        left.Should().ContainKey("vendorKey", "a key another writer owns stays with the retired device");
        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == helperId)).AttachedToLogicalDeviceId.Should().Be(targetId);
        (await db.ReadExpressionAsync(readerId)).Keys.Should().Equal($"deviceRaw:{targetId:N}");
        (await db.ReadExpressionAsync(readerId)).Body.Should().Contain(targetId.ToString("N")).And.NotContain(deviceId.ToString("N"));
        (await db.UtilityMeters.AsNoTracking().SingleAsync(row => row.Id == meterId)).SourceDeviceId.Should().Be(deviceId);
        await changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Matter)), Arg.Any<CancellationToken>());
        await alerts.Received(1).DeviceRehomedAsync(Arg.Is<DeviceRehomeAnnouncement>(item => item.OldDeviceId == deviceId && item.TargetDeviceId == targetId
            && item.OldDeviceName == "Kitchen" && item.TargetDeviceName == "Kitchen" && item.OldRetired), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Only_source_rehome_of_an_exposure_that_holds_only_the_flag_and_name_leaves_no_row_on_the_retired_device()
    {
        var name = $"{nameof(Only_source_rehome_of_an_exposure_that_holds_only_the_flag_and_name_leaves_no_row_on_the_retired_device)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, name, "Outlet", null, DateTimeOffset.UtcNow);
        await SeedAsync(name, pluginId, DeviceType.Outlet, new LogicalDevice(deviceId, "Outlet", "Kitchen", null, source, DateTimeOffset.UtcNow),
            [source.Id], seed =>
            {
                seed.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, pluginId, JsonDocument.Parse("""{"isExposed": true}"""), DateTimeOffset.UtcNow));
                return Task.CompletedTask;
            });

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        (await db.DeviceCloudExposures.AsNoTracking().Select(row => row.LogicalDeviceId).ToListAsync()).Should().Equal(result.Rehome!.TargetDeviceId);
    }

    [Fact]
    public async Task Merged_rehome_gives_the_new_device_the_exposure_and_moves_nothing_else()
    {
        var name = $"{nameof(Merged_rehome_gives_the_new_device_the_exposure_and_moves_nothing_else)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var changed = new DeviceSource(pluginId, $"changed-{name}", "Outlet", null, DateTimeOffset.UtcNow);
        var remaining = new DeviceSource(pluginId, $"remaining-{name}", "Outlet", null, DateTimeOffset.UtcNow);
        var owner = new LogicalDevice(deviceId, "Outlet", "Kitchen", null, changed, DateTimeOffset.UtcNow);
        owner.AttachSource(remaining, DateTimeOffset.UtcNow.AddTicks(1));
        var helperId = Guid.NewGuid();
        await SeedAsync(name, pluginId, DeviceType.Outlet, owner, [changed.Id, remaining.Id], async seed =>
        {
            seed.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, pluginId, JsonDocument.Parse(ExposedAs), DateTimeOffset.UtcNow));
            seed.Helpers.Add(new Helper(helperId, HelperType.Boolean, "kettle_on", "Kettle on", "false", "{}", deviceId, await SeedUserAsync(seed), DateTimeOffset.UtcNow));
        });
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var changes = Substitute.For<IChangeChannel>();

        await using var db = WatchedDbContext.Create(name, changes, ensureFresh: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Announcer(alerts), Substitute.For<IDeviceExposureAnnouncer>())
            .ApplyAsync(changed.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);

        var targetId = result.Rehome!.TargetDeviceId;
        (await ExposureAsync(db, targetId))!.Should().ContainKey("isExposed").And.ContainKey("matterBridgeName").And.NotContainKey("vendorKey");
        (await ExposureAsync(db, deviceId))!.Should().ContainKey("isExposed").And.ContainKey("matterBridgeName").And.ContainKey("vendorKey");
        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == helperId)).AttachedToLogicalDeviceId.Should().Be(deviceId);
        await changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Matter)), Arg.Any<CancellationToken>());
        await alerts.Received(1).DeviceRehomedAsync(Arg.Is<DeviceRehomeAnnouncement>(item => item.OldDeviceId == deviceId && !item.OldRetired), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Return_to_a_retired_device_from_a_device_with_no_other_source_moves_exposure_and_helpers_back()
    {
        var name = $"{nameof(Return_to_a_retired_device_from_a_device_with_no_other_source_moves_exposure_and_helpers_back)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, name, "Outlet", null, DateTimeOffset.UtcNow);
        var helperId = Guid.NewGuid();
        await SeedAsync(name, pluginId, DeviceType.Outlet, new LogicalDevice(firstId, "Outlet", "Kitchen", null, source, DateTimeOffset.UtcNow),
            [source.Id], async seed =>
            {
                seed.DeviceCloudExposures.Add(new DeviceCloudExposure(firstId, pluginId, JsonDocument.Parse(ExposedAs), DateTimeOffset.UtcNow));
                seed.Helpers.Add(new Helper(helperId, HelperType.Boolean, "kettle_on", "Kettle on", "false", "{}", firstId, await SeedUserAsync(seed), DateTimeOffset.UtcNow));
            });

        var alerts = Substitute.For<IDeviceModelAlerts>();
        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal, Announcer(alerts));
        var away = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);
        var back = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Outlet, "outlet.state"), CancellationToken.None);

        back.Rehome!.TargetDeviceId.Should().Be(firstId);
        await alerts.Received(1).DeviceRehomedAsync(Arg.Is<DeviceRehomeAnnouncement>(item => item.OldDeviceId == away.Rehome!.TargetDeviceId
            && item.TargetDeviceId == firstId && item.OldDeviceName == "Kitchen" && item.TargetDeviceName == "Kitchen" && item.OldRetired
            && item.Exposure != null),
            Arg.Any<CancellationToken>());
        (await ExposureAsync(db, firstId))!.Should().ContainKey("isExposed").And.ContainKey("matterBridgeName");
        (await ExposureAsync(db, away.Rehome!.TargetDeviceId)).Should().BeNull("the device the source left is retired and gives its exposure back");
        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == helperId)).AttachedToLogicalDeviceId.Should().Be(firstId);
    }

    [Fact]
    public async Task Return_from_a_device_that_kept_another_source_leaves_it_exposed_and_the_returning_device_unexposed()
    {
        var name = $"{nameof(Return_from_a_device_that_kept_another_source_leaves_it_exposed_and_the_returning_device_unexposed)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, name, "Outlet", null, DateTimeOffset.UtcNow);
        var first = new LogicalDevice(Guid.NewGuid(), "Outlet", "Kitchen", null, source, DateTimeOffset.UtcNow);
        var second = LogicalDevice.RehomeSource(first, source.Id, "Switch", null, Guid.NewGuid(), DateTimeOffset.UtcNow.AddTicks(1)).Target;
        second.AttachSource(new DeviceSource(pluginId, $"other-{name}", "Switch", null, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow.AddTicks(2));
        var helperId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(name))
        {
            seed.SeedPluginInstance(pluginId);
            seed.LogicalDevices.AddRange(first, second);
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Switch, "switch.state"), CapabilityDescriptorSerialization.Options)));
            seed.DeviceCloudExposures.Add(new DeviceCloudExposure(second.Id, pluginId, JsonDocument.Parse(ExposedAs), DateTimeOffset.UtcNow));
            seed.Helpers.Add(new Helper(helperId, HelperType.Boolean, "kettle_on", "Kettle on", "false", "{}", second.Id, await SeedUserAsync(seed), DateTimeOffset.UtcNow));
            await seed.SaveChangesAsync();
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Outlet, "outlet.state"), CancellationToken.None);

        result.Rehome!.TargetDeviceId.Should().Be(first.Id);
        result.Rehome.OldRetired.Should().BeFalse();
        (await ExposureAsync(db, second.Id))!.Should().ContainKey("isExposed").And.ContainKey("matterBridgeName");
        (await ExposureAsync(db, first.Id)).Should().BeNull();
        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == helperId)).AttachedToLogicalDeviceId.Should().Be(second.Id);
    }

    [Fact]
    public async Task Return_leaves_a_helper_on_the_retired_device_when_the_returning_device_already_has_one_of_that_name()
    {
        var name = $"{nameof(Return_leaves_a_helper_on_the_retired_device_when_the_returning_device_already_has_one_of_that_name)}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var source = new DeviceSource(pluginId, name, "Outlet", null, DateTimeOffset.UtcNow);
        var carriedId = Guid.NewGuid();
        var clashingId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedAsync(name, pluginId, DeviceType.Outlet, new LogicalDevice(firstId, "Outlet", "Kitchen", null, source, DateTimeOffset.UtcNow),
            [source.Id], async seed =>
            {
                await seed.SeedUserAsync(userId);
                seed.Helpers.Add(new Helper(carriedId, HelperType.Boolean, "kettle_on", "Kettle on", "false", "{}", firstId, userId, DateTimeOffset.UtcNow));
            });

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var gate = GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
        var away = await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Switch, "switch.state"), CancellationToken.None);
        db.Helpers.Add(new Helper(clashingId, HelperType.Boolean, "kettle_on", "Kettle on", "true", "{}", firstId, userId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor(DeviceType.Outlet, "outlet.state"), CancellationToken.None);

        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == clashingId)).AttachedToLogicalDeviceId.Should().Be(firstId);
        (await db.Helpers.AsNoTracking().SingleAsync(row => row.Id == carriedId)).AttachedToLogicalDeviceId.Should().Be(away.Rehome!.TargetDeviceId);
    }

    private static DeviceRehomeAnnouncer Announcer(IDeviceModelAlerts alerts) => new(alerts);

    private static async Task<Guid> SeedUserAsync(Reeve.Infrastructure.Persistence.ReeveDbContext seed)
    {
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        return userId;
    }

    private static async Task<Dictionary<string, string>?> ExposureAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid deviceId)
    {
        var document = await db.DeviceCloudExposures.AsNoTracking().Where(row => row.LogicalDeviceId == deviceId)
            .Select(row => row.MetadataJson).SingleOrDefaultAsync();
        return document?.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.ToString());
    }

    private static async Task SeedAsync(string name, Guid pluginId, DeviceType type, LogicalDevice device, IReadOnlyList<Guid> sourceIds,
        Func<Reeve.Infrastructure.Persistence.ReeveDbContext, Task> more)
    {
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        seed.SeedPluginInstance(pluginId);
        seed.LogicalDevices.Add(device);
        foreach (var sourceId in sourceIds)
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(type, $"{type.ToString().ToLowerInvariant()}.state"),
                    CapabilityDescriptorSerialization.Options)));
        await more(seed);
        await seed.SaveChangesAsync();
    }

    private static async Task<(Guid Current, Guid Retired, Guid Source)> SeedSwitchWithRetiredLightAsync(string name, bool rehomedBySource)
    {
        var pluginId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var s = new Reeve.Domain.Entities.DeviceSource(pluginId, $"s-{name}", "Switch", null, now.AddMinutes(-30));
        var current = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Switch", "Now", null, s, now.AddMinutes(-30));
        var retired = RetiredLight(pluginId, name, "retired", s.Id, now.AddMinutes(-20), now.AddMinutes(-10));
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        seed.SeedPluginInstance(pluginId);
        seed.LogicalDevices.AddRange(current, retired);
        seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(s.Id, null, now, now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Switch, "switch.state"),
                CapabilityDescriptorSerialization.Options)));
        await seed.SaveChangesAsync();
        if (rehomedBySource)
            await seed.LogicalDevices.Where(row => row.Id == retired.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RehomedSourceId, s.Id).SetProperty(row => row.ReplacedByDeviceId, current.Id));
        return (current.Id, retired.Id, s.Id);
    }

    private static Reeve.Domain.Entities.LogicalDevice RetiredLight(Guid pluginId, string name, string tag, Guid rehomed,
        DateTimeOffset created, DateTimeOffset retiredAt)
    {
        var throwaway = new Reeve.Domain.Entities.DeviceSource(pluginId, $"{tag}-{name}", "Light", null, created);
        var device = new Reeve.Domain.Entities.LogicalDevice(Guid.NewGuid(), "Light", tag, null, throwaway, created);
        return Reeve.Domain.Entities.LogicalDevice.RehomeSource(device, throwaway.Id, "Switch", null, Guid.NewGuid(), retiredAt).From;
    }

    private static async Task<(Guid Owner, Guid S, Guid T)> SeedMergedLightAsync(string name)
    {
        var pluginId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var created = DateTimeOffset.UtcNow.AddMinutes(-5);
        var s = new Reeve.Domain.Entities.DeviceSource(pluginId, $"s-{name}", "Light", null, created);
        var t = new Reeve.Domain.Entities.DeviceSource(pluginId, $"t-{name}", "Light", null, created);
        var light = Descriptor(DeviceType.Light, "light.state");
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        seed.SeedPluginInstance(pluginId);
        var owner = new Reeve.Domain.Entities.LogicalDevice(ownerId, "Light", "Lamp", null, s, created);
        owner.AttachSource(t, created.AddMinutes(1));
        seed.LogicalDevices.Add(owner);
        foreach (var id in new[] { s.Id, t.Id })
            seed.DeviceCurrentStates.Add(new Reeve.Domain.Entities.DeviceCurrentState(id, null, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(light,
                    CapabilityDescriptorSerialization.Options)));
        await seed.SaveChangesAsync();
        return (ownerId, s.Id, t.Id);
    }

    private sealed class FailCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("commit refused by the test");
    }

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, string key) =>
        new(type, [new CapabilityAvailability(key, CapabilityKind.Toggle, true, key)]);
}

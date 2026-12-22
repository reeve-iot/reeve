#pragma warning disable RWMACHINE001
using System.Data.Common;
using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class ModelFindingSaveScanTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class OverlongSource(Guid deviceId) : IDeviceReferenceSource
    {
        public string ObjectType => "automation";
        public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid id, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceReference>>([]);
        public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);
        public Task<IReadOnlyList<DeviceReference>> ReadForObjectAsync(Guid objectId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>([new("automation", objectId, new string('r', 300), deviceId,
                "light.brightness", null, null, DeviceReferenceKind.StateRead)]);
    }

    [Fact]
    public async Task Failed_object_scan_does_not_leave_findings_for_the_callers_next_save()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Failed_object_scan_does_not_leave_findings_for_the_callers_next_save)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, "light.isOn");
        var (_, automation, _) = await SeedAutomationAsync(db, userId, device, "light.isOn");
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var revalidator = new DeviceModelRevalidator(new EfDeviceModelFindingStore(db), [new OverlongSource(device)], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());

        await revalidator.RevalidateObjectAsync("automation", automation.Id, [], CancellationToken.None);

        db.ChangeTracker.Entries<DeviceModelFinding>().Should().BeEmpty();
        automation.SetEnabled(false, Now);
        await db.SaveChangesAsync();
        (await db.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id)).IsEnabled.Should().BeFalse();
        (await OpenFindings(db)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("repair")]
    [InlineData("delete")]
    [InlineData("move")]
    public async Task A_save_that_removes_the_broken_reference_closes_its_finding_and_enable_succeeds(string edit)
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_save_that_removes_the_broken_reference_closes_its_finding_and_enable_succeeds)}-{edit}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, "light.isOn");
        var other = await SeedDeviceAsync(db, "light.brightness");
        var (_, automation, trigger) = await SeedAutomationAsync(db, userId, device, "light.brightness");
        var revalidator = NewRevalidator(db);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle(finding => finding.Severity == FindingSeverity.Error);
        await db.Entry(automation).ReloadAsync();
        automation.ModelDisabledAtUtc.Should().NotBeNull();

        var before = await revalidator.ReadReferencedDeviceIdsAsync("automation", automation.Id, CancellationToken.None);
        switch (edit)
        {
            case "repair": trigger.Update("StateChange", TriggerJson(device, "light.isOn")); break;
            case "delete": db.AutomationTriggers.Remove(trigger); break;
            default: trigger.Update("StateChange", TriggerJson(other, "light.brightness")); break;
        }
        await db.SaveChangesAsync();
        await revalidator.RevalidateObjectAsync("automation", automation.Id, before, CancellationToken.None);

        (await OpenFindings(db)).Should().BeEmpty();
        var enabled = await NewService(db, revalidator).SetEnabledAsync(userId, automation.Id, true);
        enabled.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Moving_a_reference_to_a_broken_target_raises_the_finding_on_the_new_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Moving_a_reference_to_a_broken_target_raises_the_finding_on_the_new_device)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var original = await SeedDeviceAsync(db, "light.isOn");
        var brokenTarget = await SeedDeviceAsync(db, "light.isOn");
        var (_, automation, trigger) = await SeedAutomationAsync(db, userId, original, "light.brightness");
        var revalidator = NewRevalidator(db);
        await revalidator.RevalidateDeviceAsync(original, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle(finding => finding.DeviceId == original);
        var before = await revalidator.ReadReferencedDeviceIdsAsync("automation", automation.Id, CancellationToken.None);

        trigger.Update("StateChange", TriggerJson(brokenTarget, "light.brightness"));
        await db.SaveChangesAsync();
        await revalidator.RevalidateObjectAsync("automation", automation.Id, before, CancellationToken.None);

        (await OpenFindings(db)).Should().ContainSingle(finding => finding.DeviceId == brokenTarget
            && finding.Code == "device.capability.missing");
        await db.Entry(automation).ReloadAsync();
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_model_event_renumber_is_resolved_and_survives_passthrough_until_the_reference_is_repointed()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_model_event_renumber_is_resolved_and_survives_passthrough_until_the_reference_is_repointed)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedChannelDeviceAsync(db, 5);
        var (_, automation, trigger) = await SeedAutomationAsync(db, userId, device, "switch.channels[2].isOn");
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == device)).Sources.Single().Id;
        var eventId = Guid.NewGuid();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 5),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, device, sourceId, "capabilities-changed", "Breaking", null, null, deltas, Now));
        await db.SaveChangesAsync();
        var revalidator = NewRevalidator(db);

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Passthrough, eventId, null, ModelScanKind.JobTableRow, CancellationToken.None);

        var renumbered = (await OpenFindings(db)).Should().ContainSingle().Which;
        renumbered.Code.Should().Be("device.channel.renumbered");
        renumbered.Message.Should().StartWith("Channel 2 of device").And.EndWith("moved to number 5.");
        renumbered.ModelEventId.Should().Be(eventId);

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Passthrough, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        (await OpenFindings(db)).Should().ContainSingle().Which.Should().Match<DeviceModelFinding>(finding =>
            finding.Id == renumbered.Id && finding.Code == "device.channel.renumbered" && finding.Message == renumbered.Message);

        var before = await revalidator.ReadReferencedDeviceIdsAsync("automation", automation.Id, CancellationToken.None);
        trigger.Update("StateChange", TriggerJson(device, "switch.channels[5].isOn"));
        await db.SaveChangesAsync();
        await revalidator.RevalidateObjectAsync("automation", automation.Id, before, CancellationToken.None);

        (await OpenFindings(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_dropped_button_list_holds_across_scans_and_saves_until_a_source_lists_the_button()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_dropped_button_list_holds_across_scans_and_saves_until_a_source_lists_the_button)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedRemoteAsync(db, withButton: null);
        var (automation, trigger) = await SeedButtonAutomationAsync(db, userId, device, 2);
        var revalidator = NewRevalidator(db);
        var before = await revalidator.ReadReferencedDeviceIdsAsync("automation", automation.Id, CancellationToken.None);

        await revalidator.RevalidateObjectAsync("automation", automation.Id, before, CancellationToken.None);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().BeEmpty();

        var eventId = await AddButtonListDropEventAsync(db, device);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, eventId, new HashSet<string> { "scenecontroller.channels" }, ModelScanKind.JobTableRow, CancellationToken.None);
        var dropped = (await OpenFindings(db)).Should().ContainSingle().Which;
        dropped.Code.Should().Be("device.channel.missing");
        dropped.Severity.Should().Be(FindingSeverity.Error);
        await db.Entry(automation).ReloadAsync();
        automation.ModelDisabledAtUtc.Should().NotBeNull();

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle().Which.Id.Should().Be(dropped.Id);

        trigger.Update("DeviceEvent", ButtonTriggerJson(device, 2));
        AutomationModelBlock.ClearResumeMarker(db, automation);
        await db.SaveChangesAsync();
        await revalidator.RevalidateObjectAsync("automation", automation.Id, before, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle().Which.Id.Should().Be(dropped.Id);

        await DescribeRemoteAsync(db, device, withButton: 2);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().BeEmpty();
        await db.Entry(automation).ReloadAsync();
        automation.IsEnabled.Should().BeFalse("the trigger write cleared the resume marker");
        automation.DisabledReason.Should().BeNull();
    }

    [Fact]
    public async Task A_renumbered_button_then_a_dropped_list_still_holds_on_the_next_scan()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_renumbered_button_then_a_dropped_list_still_holds_on_the_next_scan)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedRemoteAsync(db, withButton: 3);
        await SeedButtonAutomationAsync(db, userId, device, 2);
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == device)).Sources.Single().Id;
        var renumber = Guid.NewGuid();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, "scenecontroller.channels", 2, 3),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(renumber, device, sourceId, "capabilities-changed", "Breaking", null, null, deltas, Now));
        await db.SaveChangesAsync();
        var revalidator = NewRevalidator(db);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, renumber, null, ModelScanKind.JobTableRow, CancellationToken.None);
        var held = (await OpenFindings(db)).Should().ContainSingle().Which;
        held.Code.Should().Be("device.channel.renumbered");

        await DescribeRemoteAsync(db, device, withButton: null);
        var eventId = await AddButtonListDropEventAsync(db, device);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, eventId, new HashSet<string> { "scenecontroller.channels" }, ModelScanKind.JobTableRow, CancellationToken.None);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        (await OpenFindings(db)).Should().ContainSingle().Which.Id.Should().Be(held.Id);
    }

    [Fact]
    public async Task A_removed_channels_label_survives_later_model_events_and_the_operators_own_name_wins()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_removed_channels_label_survives_later_model_events_and_the_operators_own_name_wins)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedChannelDeviceAsync(db, 3);
        await SeedAutomationAsync(db, userId, device, "switch.channels[2].isOn");
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == device)).Sources.Single().Id;
        async Task<Guid> RecordAsync(params DescriptorDelta[] deltas)
        {
            var id = Guid.NewGuid();
            db.DeviceModelEvents.Add(new DeviceModelEvent(id, device, sourceId, "capabilities-changed", "Breaking", null, null,
                JsonSerializer.Serialize(deltas, CapabilityDescriptorSerialization.Options), Now));
            await db.SaveChangesAsync();
            return id;
        }
        var revalidator = NewRevalidator(db);

        var removal = await RecordAsync(new DescriptorDelta(DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, "switch.channels", 2, Label: "Kitchen light"));
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, removal, null, ModelScanKind.JobTableRow, CancellationToken.None);
        var opened = (await OpenFindings(db)).Should().ContainSingle().Which;
        opened.Message.Should().Contain("(Kitchen light)");

        var unrelated = await RecordAsync(new DescriptorDelta(DescriptorDeltaKind.ChannelAdded, DescriptorDeltaCategory.Additive, "switch.channels", NewNumber: 4));
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, unrelated, null, ModelScanKind.JobTableRow, CancellationToken.None);
        var afterEvent = (await OpenFindings(db)).Should().ContainSingle().Which;
        afterEvent.Id.Should().Be(opened.Id);
        afterEvent.ModelEventId.Should().Be(unrelated);
        afterEvent.Message.Should().Contain("(Kitchen light)");

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle().Which.Message.Should().Contain("(Kitchen light)");

        db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device, "switch.channels", 2, "Porch"));
        await db.SaveChangesAsync();
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        (await OpenFindings(db)).Should().ContainSingle(finding => finding.Code == "device.channel.missing").Which.Message.Should().Contain("(Porch)");
    }

    [Fact]
    public async Task Identity_replacement_message_is_reported_by_the_event_scan()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Identity_replacement_message_is_reported_by_the_event_scan)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedChannelDeviceAsync(db, 3);
        await SeedAutomationAsync(db, userId, device, "switch.channels[2].isOn");
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == device)).Sources.Single().Id;
        var eventId = Guid.NewGuid();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelIdentityChanged, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 2),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, device, sourceId, "capabilities-changed", "Breaking", null, null, deltas, Now));
        await db.SaveChangesAsync();

        await NewRevalidator(db).RevalidateDeviceAsync(device, RevalidationMode.Passthrough, eventId, null, ModelScanKind.JobTableRow, CancellationToken.None);

        (await OpenFindings(db)).Should().ContainSingle().Which.Message.Should()
            .StartWith("Channel 2 of device").And.EndWith("was replaced.");
    }

    [Fact]
    public async Task Unresolved_identity_replacement_remains_open_after_the_event_scan()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Unresolved_identity_replacement_remains_open_after_the_event_scan)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedChannelDeviceAsync(db, 3);
        var (_, automation, _) = await SeedAutomationAsync(db, userId, device, "switch.channels[2].isOn");
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == device)).Sources.Single().Id;
        var eventId = Guid.NewGuid();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelIdentityChanged, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 2),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, device, sourceId, "capabilities-changed", "Breaking", null, null, deltas, Now));
        await db.SaveChangesAsync();
        var revalidator = NewRevalidator(db);

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, eventId, null, ModelScanKind.JobTableRow, CancellationToken.None);

        var opened = (await OpenFindings(db)).Should().ContainSingle().Which;
        opened.Code.Should().Be("device.channel.renumbered");
        opened.Message.Should().StartWith("Channel 2 of device").And.EndWith("was replaced.");
        opened.ModelEventId.Should().Be(eventId);
        (await db.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id)).IsEnabled.Should().BeFalse();

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Passthrough, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        (await OpenFindings(db)).Should().ContainSingle().Which.Should().Match<DeviceModelFinding>(finding =>
            finding.Id == opened.Id && finding.Code == opened.Code && finding.Message == opened.Message
            && finding.ModelEventId == eventId);
    }

    [Fact]
    public async Task A_save_keeps_an_existing_warning_and_a_device_scan_raises_it_to_error()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_save_keeps_an_existing_warning_and_a_device_scan_raises_it_to_error)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, descriptorKeys: null);
        var (_, automation, _) = await SeedAutomationAsync(db, userId, device, "light.brightness");
        var revalidator = NewRevalidator(db);
        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        var warning = (await OpenFindings(db)).Single();
        warning.Severity.Should().Be(FindingSeverity.Warning);
        await DescribeAsync(db, device, "light.isOn");

        await revalidator.RevalidateObjectAsync("automation", automation.Id, [], CancellationToken.None);

        (await OpenFindings(db)).Single().Should().Match<DeviceModelFinding>(finding => finding.Id == warning.Id && finding.Severity == FindingSeverity.Warning);

        await revalidator.RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);

        (await OpenFindings(db)).Single().Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public async Task One_blocking_predicate_gives_the_same_answer_to_the_scan_the_enable_gate_create_update_and_the_counts()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(One_blocking_predicate_gives_the_same_answer_to_the_scan_the_enable_gate_create_update_and_the_counts)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, "light.isOn");
        var own = await SeedBareAutomationAsync(db, userId);
        var viaWorkflow = await SeedBareAutomationAsync(db, userId);
        var both = await SeedBareAutomationAsync(db, userId);
        var warningsOnly = await SeedBareAutomationAsync(db, userId);
        var clean = await SeedBareAutomationAsync(db, userId);
        db.DeviceModelFindings.AddRange(
            Finding(device, "automation", own.Id, FindingSeverity.Error, "own"),
            Finding(device, "workflow", viaWorkflow.WorkflowId, FindingSeverity.Error, "wf"),
            Finding(device, "automation", both.Id, FindingSeverity.Error, "both-own"),
            Finding(device, "workflow", both.WorkflowId, FindingSeverity.Error, "both-wf"),
            Finding(device, "automation", warningsOnly.Id, FindingSeverity.Warning, "warn-own"),
            Finding(device, "workflow", warningsOnly.WorkflowId, FindingSeverity.Warning, "warn-wf"));
        await db.SaveChangesAsync();
        var expected = new Dictionary<Guid, (bool Blocked, int Count)>
        {
            [own.Id] = (true, 1), [viaWorkflow.Id] = (true, 1), [both.Id] = (true, 2), [warningsOnly.Id] = (false, 0), [clean.Id] = (false, 0),
        };
        var service = NewService(db, Substitute.For<IDeviceModelRevalidator>());

        await new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.References)), null, Now, CancellationToken.None);
        foreach (var (id, answer) in expected)
        {
            await db.Entry(await db.Automations.SingleAsync(item => item.Id == id)).ReloadAsync();
            (await db.Automations.SingleAsync(item => item.Id == id)).IsEnabled.Should().Be(!answer.Blocked, "the scan disables exactly the blocked ones");
        }

        foreach (var (id, answer) in expected)
        {
            var enable = () => service.SetEnabledAsync(userId, id, true);
            if (answer.Blocked) await enable.Should().ThrowAsync<AutomationBlockedByDeviceModelException>();
            else (await enable()).IsEnabled.Should().BeTrue();
        }

        foreach (var automation in await db.Automations.ToListAsync()) automation.SetEnabled(true, Now);
        await db.SaveChangesAsync();
        foreach (var (id, answer) in expected)
        {
            var automation = await db.Automations.SingleAsync(item => item.Id == id);
            await service.UpdateAutomationAsync(userId, id, new UpdateAutomationRequest("Renamed", null, automation.WorkflowId, null));
            await db.Entry(automation).ReloadAsync();
            automation.IsEnabled.Should().Be(!answer.Blocked, "an update disables exactly the blocked ones");
        }

        var counts = (await service.GetAutomationsAsync(userId)).ToDictionary(item => item.Id, item => item.ModelFindingCount);
        var queried = await new EfDeviceModelFindingQuery(db, db.WorkflowStore()).CountOpenErrorsByObjectAsync("automation", expected.Keys.ToArray(), CancellationToken.None);
        foreach (var (id, answer) in expected)
        {
            counts[id].Should().Be(answer.Count);
            queried.GetValueOrDefault(id).Should().Be(answer.Count);
            (await service.GetAutomationAsync(userId, id)).ModelFindingCount.Should().Be(answer.Count);
        }
    }

    [Fact]
    public async Task An_enable_waits_for_a_scan_holding_the_automation_row_and_then_sees_its_error()
    {
        var dbName = $"{nameof(An_enable_waits_for_a_scan_holding_the_automation_row_and_then_sees_its_error)}-{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(seed, "light.isOn");
        var automation = await SeedBareAutomationAsync(seed, userId, enabled: false);
        await using var scanDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        await using var enableDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        await using var scan = await scanDb.Database.BeginTransactionAsync();
        scanDb.DeviceModelFindings.Add(Finding(device, "automation", automation.Id, FindingSeverity.Error, "uncommitted"));
        await scanDb.SaveChangesAsync();
        await AutomationModelBlock.LockAsync(scanDb, [automation.Id], CancellationToken.None);

        var enable = NewService(enableDb, NewRevalidator(enableDb)).SetEnabledAsync(userId, automation.Id, true);

        (await Task.WhenAny(enable, Task.Delay(TimeSpan.FromMilliseconds(500)))).Should().NotBeSameAs(enable, "the enable queues on the row the scan holds");
        await scan.CommitAsync();
        var act = async () => await enable;
        await act.Should().ThrowAsync<AutomationBlockedByDeviceModelException>();
        (await seed.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id)).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_scan_waits_for_an_enable_holding_the_automation_row_and_then_disables_the_automation()
    {
        var dbName = $"{nameof(A_scan_waits_for_an_enable_holding_the_automation_row_and_then_disables_the_automation)}-{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(seed, "light.isOn");
        var automation = await SeedBareAutomationAsync(seed, userId, enabled: false);
        seed.DeviceModelFindings.Add(Finding(device, "automation", automation.Id, FindingSeverity.Error, "committed"));
        await seed.SaveChangesAsync();
        await using var enableDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        await using var scanDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        await using var enable = await enableDb.Database.BeginTransactionAsync();
        await AutomationModelBlock.LockAsync(enableDb, [automation.Id], CancellationToken.None);
        var held = await enableDb.Automations.SingleAsync(item => item.Id == automation.Id);
        held.SetEnabled(true, Now);
        await enableDb.SaveChangesAsync();

        var scan = new EfDeviceModelFindingStore(scanDb).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.References)), null, Now, CancellationToken.None);

        (await Task.WhenAny(scan, Task.Delay(TimeSpan.FromMilliseconds(500)))).Should().NotBeSameAs(scan, "the scan queues on the row the enable holds");
        await enable.CommitAsync();
        await scan;
        (await seed.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id)).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Updating_deleting_a_trigger_and_deleting_an_automation_scan_the_devices_referenced_before_the_write()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Updating_deleting_a_trigger_and_deleting_an_automation_scan_the_devices_referenced_before_the_write)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, "light.isOn");
        var (workflowId, automation, trigger) = await SeedAutomationAsync(db, userId, device, "light.isOn");
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.ReadReferencedDeviceIdsAsync("automation", automation.Id, Arg.Any<CancellationToken>()).Returns(new[] { device });
        var service = NewService(db, revalidator);

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, workflowId, null));
        await service.DeleteTriggerAsync(userId, automation.Id, trigger.Id);
        await service.DeleteAutomationAsync(userId, automation.Id);

        await revalidator.Received(3).RevalidateObjectAsync("automation", automation.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { device })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rebinding_to_a_workflow_with_an_open_error_disables_the_automation_and_a_clean_one_clears_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Rebinding_to_a_workflow_with_an_open_error_disables_the_automation_and_a_clean_one_clears_it)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(db, "light.isOn");
        var automation = await SeedBareAutomationAsync(db, userId);
        var broken = await SeedBareAutomationAsync(db, userId);
        var clean = await SeedBareAutomationAsync(db, userId);
        db.DeviceModelFindings.Add(Finding(device, "workflow", broken.WorkflowId, FindingSeverity.Error, "wf"));
        await db.SaveChangesAsync();
        var service = NewService(db, Substitute.For<IDeviceModelRevalidator>());

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, broken.WorkflowId, null));
        await db.Entry(automation).ReloadAsync();
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().NotBeNull();

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, clean.WorkflowId, null));
        await db.Entry(automation).ReloadAsync();
        automation.ModelDisabledAtUtc.Should().BeNull();
    }

    private sealed class FailingSecondSave : SaveChangesInterceptor
    {
        private int saves;
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Armed && Interlocked.Increment(ref saves) == 2 ? throw new InvalidOperationException("sync save failed")
                : ValueTask.FromResult(result);
    }

    private sealed class FailingCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            Armed ? throw new InvalidOperationException("commit failed") : ValueTask.FromResult(result);
    }

    [Theory]
    [InlineData("automation-sync")]
    [InlineData("commit")]
    public async Task A_failure_after_the_findings_were_saved_rolls_them_back_and_keeps_the_callers_pending_edits(string failure)
    {
        var dbName = $"{nameof(A_failure_after_the_findings_were_saved_rolls_them_back_and_keeps_the_callers_pending_edits)}-{failure}-{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(seed, "light.isOn");
        var (_, automation, broken) = await SeedAutomationAsync(seed, userId, device, "light.brightness");
        var spareDeleted = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange", TriggerJson(device, "light.isOn"), true, Now);
        var spareEdited = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange", TriggerJson(device, "light.isOn"), true, Now);
        seed.AutomationTriggers.AddRange(spareDeleted, spareEdited);
        await seed.SaveChangesAsync();

        var syncFailure = new FailingSecondSave();
        var commitFailure = new FailingCommit();
        await using var db = GatedContext(dbName, failure == "commit" ? commitFailure : syncFailure);
        var triggers = await db.AutomationTriggers.Where(item => item.AutomationId == automation.Id).ToListAsync();
        db.AutomationTriggers.Remove(triggers.Single(item => item.Id == spareDeleted.Id));
        triggers.Single(item => item.Id == spareEdited.Id).Update("StateChange", TriggerJson(device, "light.brightness"));
        syncFailure.Armed = failure != "commit";
        commitFailure.Armed = failure == "commit";

        var scan = () => NewRevalidator(db).RevalidateDeviceAsync(device, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, CancellationToken.None);
        await scan.Should().ThrowAsync<InvalidOperationException>();
        syncFailure.Armed = false;
        commitFailure.Armed = false;

        db.ChangeTracker.Entries<DeviceModelFinding>().Should().BeEmpty();
        (await OpenFindings(seed)).Should().BeEmpty();
        await db.SaveChangesAsync();
        await using var check = GatedContext(dbName, null);
        var stored = await check.AutomationTriggers.AsNoTracking().Where(item => item.AutomationId == automation.Id).ToListAsync();
        stored.Should().NotContain(item => item.Id == spareDeleted.Id);
        stored.Single(item => item.Id == spareEdited.Id).ConfigurationJson.Should().Contain("light.brightness");
        stored.Should().Contain(item => item.Id == broken.Id);
        (await OpenFindings(check)).Should().BeEmpty();
        (await check.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id)).ModelDisabledAtUtc.Should().BeNull();
    }

internal sealed class CommitGate : DbTransactionInterceptor
{
    private int armed = 1;
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref armed, 0) == 1)
        {
            Reached.TrySetResult();
            await Release.Task;
        }
        return result;
    }

    public async Task ReachedBy(Task operation)
    {
        if (await Task.WhenAny(Reached.Task, operation) == Reached.Task) return;
        await operation;
        throw new InvalidOperationException("The gated operation ended without committing.");
    }
}

internal static ReeveDbContext GatedContext(string dbName, IInterceptor? gate) =>
    new(new DbContextOptionsBuilder<ReeveDbContext>()
        .WithApplicationServices()
        .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(dbName))
        .UseTimescaleDb()
        .AddInterceptors(gate is null ? [] : [gate])
        .Options);

internal static async Task<int> PinnedPidAsync(ReeveDbContext db)
{
    await db.Database.OpenConnectionAsync();
    return await db.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
}

internal static async Task WaitingOnAdvisoryLockAsync(string dbName, int pid)
{
    await using var observer = GatedContext(dbName, null);
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (DateTime.UtcNow < deadline)
    {
        var waiting = await observer.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE pid = {pid} AND locktype = 'advisory' AND NOT granted").SingleAsync();
        if (waiting > 0) return;
        await Task.Delay(10);
    }
    throw new TimeoutException("backend never waited on an advisory lock");
}

private static Task<DeviceModelReconcileResult> ScanRaisingWorkflowErrorAsync(ReeveDbContext scanDb, Guid device, Guid workflowId) =>
    new EfDeviceModelFindingStore(scanDb).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(
        new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(),
            [new DeviceModelFindingProposal(new DeviceReference("workflow", workflowId, "node:n1:light.x", device, "light.x", null, null,
                DeviceReferenceKind.StateRead), "device.capability.missing", FindingSeverity.Error, "Missing")],
            ScanScope.References)), null, Now, CancellationToken.None);

    [Fact]
    public async Task Scan_holding_the_workflow_lock_makes_a_concurrent_switch_wait_and_end_disabled()
    {
        var dbName = $"scan-first-{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(seed, "light.isOn");
        var automation = await SeedBareAutomationAsync(seed, userId);
        var target = await SeedBareAutomationAsync(seed, userId);
        var w2 = target.WorkflowId;
        seed.Automations.Remove(target);
        await seed.SaveChangesAsync();

        var scanGate = new CommitGate();
        await using var scanDb = GatedContext(dbName, scanGate);
        var scan = Task.Run(() => ScanRaisingWorkflowErrorAsync(scanDb, device, w2));
        await scanGate.ReachedBy(scan);

        await using var updateDb = GatedContext(dbName, null);
        var pid = await PinnedPidAsync(updateDb);
        var update = Task.Run(() => NewService(updateDb, Substitute.For<IDeviceModelRevalidator>())
            .UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(automation.Name, null, w2, null)));
        var first = await Task.WhenAny(update, WaitingOnAdvisoryLockAsync(dbName, pid));
        scanGate.Release.TrySetResult();
        await scan;
        await update;

        var stored = await seed.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id);
        stored.WorkflowId.Should().Be(w2);
        first.Should().NotBeSameAs(update, "the switch must wait for the scan's workflow lock");
        stored.IsEnabled.Should().BeFalse("its new workflow has an open Error");
    }

    [Fact]
    public async Task Switch_holding_the_workflow_lock_makes_a_concurrent_scan_wait_and_see_the_new_binding()
    {
        var dbName = $"switch-first-{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await seed.SeedUserAsync(userId);
        var device = await SeedDeviceAsync(seed, "light.isOn");
        var automation = await SeedBareAutomationAsync(seed, userId);
        var target = await SeedBareAutomationAsync(seed, userId);
        var w2 = target.WorkflowId;
        seed.Automations.Remove(target);
        await seed.SaveChangesAsync();

        var updateGate = new CommitGate();
        await using var updateDb = GatedContext(dbName, updateGate);
        var update = Task.Run(() => NewService(updateDb, Substitute.For<IDeviceModelRevalidator>())
            .UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(automation.Name, null, w2, null)));
        await updateGate.ReachedBy(update);

        var scanGate = new CommitGate();
        await using var scanDb = GatedContext(dbName, scanGate);
        var pid = await PinnedPidAsync(scanDb);
        var scan = Task.Run(() => ScanRaisingWorkflowErrorAsync(scanDb, device, w2));
        var first = await Task.WhenAny(scanGate.Reached.Task, WaitingOnAdvisoryLockAsync(dbName, pid));

        updateGate.Release.TrySetResult();
        if (first == scanGate.Reached.Task)
        {
            await update;
            scanGate.Release.TrySetResult();
        }
        else
        {
            scanGate.Release.TrySetResult();
            await update;
        }
        await scan;

        var stored = await seed.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id);
        stored.WorkflowId.Should().Be(w2);
        first.Should().NotBeSameAs(scanGate.Reached.Task, "the scan must wait for the switch's workflow lock");
        stored.IsEnabled.Should().BeFalse("its new workflow has an open Error");
    }

    private static DeviceModelFinding Finding(Guid deviceId, string objectType, Guid objectId, FindingSeverity severity, string reference) =>
        new(Guid.NewGuid(), deviceId, objectType, objectId, reference, "device.capability.missing", "Missing", severity, null, Now);

    private static Task<List<DeviceModelFinding>> OpenFindings(ReeveDbContext db) =>
        db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null).ToListAsync();

    private static string TriggerJson(Guid deviceId, string key) => JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = key });

    private static DeviceModelRevalidator NewRevalidator(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new DeviceModelRevalidator(new EfDeviceModelFindingStore(db), [new AutomationTriggerReferenceSource(db)], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.ModelFindings.DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
    }

    private static AutomationService NewService(ReeveDbContext db, IDeviceModelRevalidator revalidator)
    {
        var registry = new TriggerPluginRegistry([], []);
        return new AutomationService(db, WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), registry, TestTriggerConfigProtector.For(registry), new TriggerStateConditionRegistry([]), modelRevalidator: revalidator, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>());
    }

    internal static async Task<Guid> SeedDeviceAsync(ReeveDbContext db, params string[]? descriptorKeys)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, $"source-{Guid.NewGuid():N}", "Light", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Test", null, source, Now);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        if (descriptorKeys is not null) await DescribeAsync(db, device.Id, descriptorKeys);
        return device.Id;
    }

    private static async Task DescribeAsync(ReeveDbContext db, Guid deviceId, params string[] keys)
    {
        var sourceId = (await db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == deviceId)).Sources.Single().Id;
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            keys.Select(key => new CapabilityAvailability(key, key == "light.brightness" ? CapabilityKind.Number : CapabilityKind.Toggle, true, key)).ToArray());
        var document = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        var state = await db.DeviceCurrentStates.SingleOrDefaultAsync(item => item.DeviceSourceId == sourceId);
        if (state is null) db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, Now, Now, capabilityDescriptorJson: document));
        else state.UpdateCapabilityDescriptor(document, Now);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedChannelDeviceAsync(ReeveDbContext db, int channelNumber)
    {
        var deviceId = await SeedDeviceAsync(db, descriptorKeys: null);
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == deviceId)).Sources.Single().Id;
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Switch")
        {
            Channels = [new ChannelDeclaration(channelNumber, "switch", "Switch")],
        }]);
        var document = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, Now, Now, capabilityDescriptorJson: document));
        await db.SaveChangesAsync();
        return deviceId;
    }

    internal static async Task<Automation> SeedBareAutomationAsync(ReeveDbContext db, Guid userId, bool enabled = true)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), $"WF-{Guid.NewGuid():N}", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, workflow.Id, null, enabled, false, userId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return automation;
    }

    private static async Task<(Guid WorkflowId, Automation Automation, AutomationTrigger Trigger)> SeedAutomationAsync(
        ReeveDbContext db, Guid userId, Guid deviceId, string key)
    {
        var automation = await SeedBareAutomationAsync(db, userId);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange", TriggerJson(deviceId, key), true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return (automation.WorkflowId, automation, trigger);
    }

    private static string ButtonTriggerJson(Guid deviceId, int button) => JsonSerializer.Serialize(new { deviceId, buttonIndex = button });

    private static async Task<(Automation Automation, AutomationTrigger Trigger)> SeedButtonAutomationAsync(
        ReeveDbContext db, Guid userId, Guid deviceId, int button)
    {
        var automation = await SeedBareAutomationAsync(db, userId);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "DeviceEvent", ButtonTriggerJson(deviceId, button), true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return (automation, trigger);
    }

    private static async Task<Guid> SeedRemoteAsync(ReeveDbContext db, int? withButton)
    {
        var deviceId = await SeedDeviceAsync(db, descriptorKeys: null);
        await DescribeRemoteAsync(db, deviceId, withButton);
        return deviceId;
    }

    private static async Task DescribeRemoteAsync(ReeveDbContext db, Guid deviceId, int? withButton)
    {
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == deviceId)).Sources.Single().Id;
        var capabilities = new List<CapabilityAvailability>
        {
            new("scenecontroller.batteryLevel", CapabilityKind.Number, false, "Battery"),
        };
        if (withButton is { } button)
            capabilities.Add(new("scenecontroller.channels", CapabilityKind.Channel, false, "Buttons")
            {
                Channels = [new ChannelDeclaration(button, $"b{button}", $"Button {button}", Controllable: false)],
            });
        var document = JsonSerializer.SerializeToDocument(new CapabilityAvailabilityDescriptor(DeviceType.SceneController, capabilities),
            CapabilityDescriptorSerialization.Options);
        var state = await db.DeviceCurrentStates.SingleOrDefaultAsync(item => item.DeviceSourceId == sourceId);
        if (state is null) db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, Now, Now, capabilityDescriptorJson: document));
        else state.UpdateCapabilityDescriptor(document, Now);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> AddButtonListDropEventAsync(ReeveDbContext db, Guid deviceId)
    {
        var sourceId = (await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == deviceId)).Sources.Single().Id;
        var eventId = Guid.NewGuid();
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, "scenecontroller.channels"),
        }, CapabilityDescriptorSerialization.Options);
        db.DeviceModelEvents.Add(new DeviceModelEvent(eventId, deviceId, sourceId, "capabilities-changed", "Breaking", null, null, deltas, Now));
        await db.SaveChangesAsync();
        return eventId;
    }
}

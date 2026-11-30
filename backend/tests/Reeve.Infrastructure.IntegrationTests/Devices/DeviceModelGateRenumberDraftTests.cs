using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.IntegrationTests.Locks;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelGateRenumberDraftTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private sealed record Rig(string Name, Guid User, Guid DeviceId, Guid SourceId, Guid OtherDevice, Guid Drafted, Guid PublishedOnly,
        Guid Unrelated, Guid Automation);

    private static CapabilityAvailabilityDescriptor Strip(int movedNumber) => new(DeviceType.Outlet,
    [
        new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(1, "sock-1", "Socket 1"), new ChannelDeclaration(movedNumber, "sock-3", "Socket")],
        },
    ]);

    private static string Definition(Guid device, int number, bool value = true) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            Node("set", "SetDeviceState", new Dictionary<string, object>
            {
                ["DeviceId"] = device.ToString(), ["CanonicalCapabilityKey"] = $"outlet.channels[{number}].isOn", ["Value"] = value,
            }),
            Node("get", "GetDeviceBoolProperty", new Dictionary<string, object>
            {
                ["Device"] = device.ToString(), ["CanonicalCapabilityKey"] = "outlet.channels[1].isOn",
            }),
            Node("cam", "SendCameraNotification", new Dictionary<string, object> { ["Device"] = device.ToString() }),
        },
        edges = Array.Empty<object>(),
    });

    private static object Node(string id, string block, Dictionary<string, object> configuration) =>
        new { id, blockTypeId = block, position = new { x = 0, y = 0 }, configuration };

    private static async Task<Workflow> SeedWorkflowAsync(ReeveDbContext db, Guid user, string title, string published, string? draft)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), title, null, SeededWorkflow.WellFormed(published), null, null, true, user, Now, null);
        await db.SeedWorkflowAsync(workflow);
        if (draft is null) return workflow;
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(draft), null, null, user, Now);
        db.WorkflowStore().WorkflowVersions.Add(version);
        await db.WorkflowStore().SaveChangesAsync();
        workflow.SetDraftVersion(version, Now);
        await db.WorkflowStore().SaveChangesAsync();
        return workflow;
    }

    private static async Task<Rig> SeedAsync(string testName)
    {
        var name = $"{testName}-{Guid.NewGuid():N}";
        var plugin = Guid.NewGuid();
        var user = Guid.NewGuid();
        var (deviceId, other) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = await TestDbContextFactory.CreateAsync(name);
        db.SeedPluginInstance(plugin);
        await db.SeedUserAsync(user);
        var source = new DeviceSource(plugin, name, "Outlet", null, Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Outlet", "Strip", null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Strip(3), CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();

        var drafted = await SeedWorkflowAsync(db, user, "Drafted", Definition(deviceId, 3), Definition(deviceId, 3, value: false));
        var publishedOnly = await SeedWorkflowAsync(db, user, "Published only", Definition(deviceId, 3), null);
        var unrelated = await SeedWorkflowAsync(db, user, "Unrelated", Definition(other, 3), Definition(other, 3));
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, publishedOnly.Id, null, true, false, user, Now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = "outlet.channels[3].isOn", toValue = "true" }), true, Now));
        await db.SaveChangesAsync();
        return new Rig(name, user, deviceId, source.Id, other, drafted.Id, publishedOnly.Id, unrelated.Id, automation.Id);
    }

    private static ReeveDbContext Open(Rig rig, params IInterceptor[] interceptors) =>
        TestDbContextFactory.Create(rig.Name, false, false, interceptors);

    private static DeviceModelGate Gate(ReeveDbContext db)
    {
        var signal = new DeviceModelJobSignal();
        return GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal);
    }

    private static Task<DeviceModelGateResult> RenumberAsync(ReeveDbContext db, Rig rig) =>
        Gate(db).ApplyAsync(rig.SourceId, ModelChangeOrigin.Discovery, Strip(4), CancellationToken.None);

    private sealed record Versions(string? Draft, string? Current, Guid? DraftId, Guid? CurrentId, int Count);

    private static async Task<Versions> ReadAsync(Rig rig, Guid workflowId)
    {
        await using var db = Open(rig);
        var store = db.WorkflowStore();
        var workflow = await store.Workflows.AsNoTracking().Include(item => item.DraftVersion).Include(item => item.CurrentVersion)
            .SingleAsync(item => item.Id == workflowId);
        return new Versions(workflow.DraftVersion?.DefinitionJson, workflow.CurrentVersion?.DefinitionJson, workflow.DraftVersionId,
            workflow.CurrentVersionId, await store.WorkflowVersions.AsNoTracking().CountAsync(item => item.WorkflowId == workflowId));
    }

    private static string KeyOf(string definition, string nodeId) => JsonNode.Parse(definition)!["nodes"]!.AsArray()
        .Single(node => node!["id"]!.GetValue<string>() == nodeId)!["configuration"]!["CanonicalCapabilityKey"]!.GetValue<string>();

    private static JsonNode ConfigOf(string definition, string nodeId) => JsonNode.Parse(definition)!["nodes"]!.AsArray()
        .Single(node => node!["id"]!.GetValue<string>() == nodeId)!["configuration"]!;

    private static async Task DrainWorkerAsync(Rig rig)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Open(rig));
        services.AddSingleton<IDeviceModelJobSignal>(new DeviceModelJobSignal());
        services.AddScoped<IDeviceModelJobStore, EfDeviceModelJobStore>();
        services.AddScoped<IDeviceModelFindingStore, EfDeviceModelFindingStore>();
        services.AddScoped<IDeviceReferenceSource, AutomationTriggerReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, SceneActionReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, ChannelLabelReferenceSource>();
        services.AddScoped<IDeviceReferenceSource>(provider =>
            new WorkflowReferenceSource(provider.GetRequiredService<ReeveDbContext>(), provider.GetRequiredService<ReeveDbContext>().WorkflowStore()));
        services.AddScoped<IDeviceReferenceSource>(provider =>
            new AutomationInputReferenceSource(provider.GetRequiredService<ReeveDbContext>(), provider.GetRequiredService<ReeveDbContext>().WorkflowStore()));
        services.AddSingleton(clock);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IAutomationTriggerReloader>());
        services.AddSingleton(Substitute.For<IDeviceModelFindingDeltaNotifier>());
        services.AddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.AddSingleton(Substitute.For<IDeviceModelRedescribeHandler>());
        services.AddScoped<IDeviceModelRevalidator, DeviceModelRevalidator>();
        await using var provider = services.BuildServiceProvider();
        var worker = new DeviceModelJobWorker(provider.GetRequiredService<IServiceScopeFactory>(), new DeviceModelJobSignal(),
            Options.Create(new CoordinationOptions()), Options.Create(new DeviceModelOptions()), NullLogger<DeviceModelJobWorker>.Instance, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), new Reeve.Tests.Shared.TestTriggerSync.SettablePhase());
        for (var turn = 0; turn < 20 && await worker.RunOneAsync(CancellationToken.None); turn++) { }
    }

    [Fact]
    public async Task A_draft_block_moves_to_the_new_channel_number_and_keeps_the_rest_of_the_draft()
    {
        var rig = await SeedAsync(nameof(A_draft_block_moves_to_the_new_channel_number_and_keeps_the_rest_of_the_draft));
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        var after = await ReadAsync(rig, rig.Drafted);

        KeyOf(after.Draft!, "set").Should().Be("outlet.channels[4].isOn");
        ConfigOf(after.Draft!, "set")["DeviceId"]!.GetValue<string>().Should().Be(rig.DeviceId.ToString());
        ConfigOf(after.Draft!, "set")["Value"]!.GetValue<bool>().Should().BeFalse("only the key moves");
        KeyOf(after.Draft!, "get").Should().Be("outlet.channels[1].isOn", "a channel that did not move keeps its key");
        ConfigOf(after.Draft!, "cam")["Device"]!.GetValue<string>().Should().Be(rig.DeviceId.ToString());
        after.Count.Should().Be(2, "the draft is edited in place and no version is added");
    }

    [Fact]
    public async Task A_draft_rewrite_keeps_the_folder_of_its_workflow()
    {
        var rig = await SeedAsync(nameof(A_draft_rewrite_keeps_the_folder_of_its_workflow));
        var folder = new AutomationFolder(Guid.NewGuid(), "Kept", null, null, rig.User, Now);
        await using (var seed = Open(rig))
        {
            seed.AutomationFolders.Add(folder);
            await seed.SaveChangesAsync();
            await seed.WorkflowStore().Database.ExecuteSqlAsync(
                $"UPDATE automation.workflows SET host_metadata = jsonb_build_object('folderId', {folder.Id.ToString("D")}) WHERE id = {rig.Drafted}");
        }

        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        KeyOf((await ReadAsync(rig, rig.Drafted)).Draft!, "set").Should().Be("outlet.channels[4].isOn", "the draft was rewritten");
        await using var check = Open(rig);
        (await check.WorkflowStore().Workflows.AsNoTracking().SingleAsync(item => item.Id == rig.Drafted)).HostMetadata
            .Should().Equal(new Dictionary<string, string> { ["folderId"] = folder.Id.ToString("D") });
    }

    [Fact]
    public async Task The_published_version_is_untouched_and_the_scan_keeps_its_renumbered_finding()
    {
        var rig = await SeedAsync(nameof(The_published_version_is_untouched_and_the_scan_keeps_its_renumbered_finding));
        var before = await ReadAsync(rig, rig.Drafted);
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        await DrainWorkerAsync(rig);

        var after = await ReadAsync(rig, rig.Drafted);
        after.Current.Should().Be(before.Current);
        after.CurrentId.Should().Be(before.CurrentId);
        KeyOf(after.Current!, "set").Should().Be("outlet.channels[3].isOn");
        await using var check = Open(rig);
        var findings = await check.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null && item.ObjectType == "workflow").ToListAsync();
        findings.Should().Contain(item => item.ObjectId == rig.Drafted && item.Code == DeviceModelFindingCodes.ChannelRenumbered);
        findings.Should().Contain(item => item.ObjectId == rig.PublishedOnly && item.Code == DeviceModelFindingCodes.ChannelRenumbered);
        findings.Should().NotBeEmpty().And.OnlyContain(item => item.ObjectId != rig.Unrelated);
        var automation = await check.Automations.AsNoTracking().SingleAsync(item => item.Id == rig.Automation);
        automation.ModelDisabledAtUtc.Should().NotBeNull("the workflow it runs stays broken until a repaired version is published");
    }

    [Fact]
    public async Task A_workflow_without_a_draft_gets_none_and_nothing_is_published()
    {
        var rig = await SeedAsync(nameof(A_workflow_without_a_draft_gets_none_and_nothing_is_published));
        var before = await ReadAsync(rig, rig.PublishedOnly);
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        var after = await ReadAsync(rig, rig.PublishedOnly);

        after.DraftId.Should().BeNull();
        after.CurrentId.Should().Be(before.CurrentId);
        after.Current.Should().Be(before.Current);
        after.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_draft_that_does_not_reference_the_device_is_untouched()
    {
        var rig = await SeedAsync(nameof(A_draft_that_does_not_reference_the_device_is_untouched));
        var before = await ReadAsync(rig, rig.Unrelated);
        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        var after = await ReadAsync(rig, rig.Unrelated);

        after.Should().BeEquivalentTo(before);
        KeyOf(after.Draft!, "set").Should().Be("outlet.channels[3].isOn", "the other device's channel 3 did not move");
    }

    [Fact]
    public async Task The_same_report_sent_again_rewrites_nothing_more()
    {
        var rig = await SeedAsync(nameof(The_same_report_sent_again_rewrites_nothing_more));
        await using (var db = Open(rig)) await RenumberAsync(db, rig);
        var first = await ReadAsync(rig, rig.Drafted);

        DeviceModelGateResult again;
        await using (var db = Open(rig)) again = await RenumberAsync(db, rig);

        again.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await ReadAsync(rig, rig.Drafted)).Should().BeEquivalentTo(first);
        await using var check = Open(rig);
        (await check.AuditEntries.CountAsync(item => item.EventType == ChannelRenumberRewrite.AuditEventType && item.Scope == "workflow")).Should().Be(1);
    }

    [Fact]
    public async Task Applying_the_same_plan_to_a_rewritten_draft_finds_nothing_to_move()
    {
        var rig = await SeedAsync(nameof(Applying_the_same_plan_to_a_rewritten_draft_finds_nothing_to_move));
        var plan = new Dictionary<ChannelRenumberKey, int?> { [new ChannelRenumberKey("outlet.channels", 3)] = 4 };

        async Task<IReadOnlyList<ChannelRewriteRecord>> ApplyAsync()
        {
            await using var db = Open(rig);
            await using var transaction = await db.Database.BeginTransactionAsync();
            var records = await new ChannelRenumberRewrite(db, GateTestKit.Drafts(db), NullLogger.Instance, new ModelChangeEntries())
                .ApplyAsync(rig.DeviceId, Guid.NewGuid(), plan, [Strip(4)], Now, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return records;
        }

        var first = await ApplyAsync();
        var second = await ApplyAsync();

        first.Should().Contain(item => item.ObjectType == "workflow" && item.ObjectId == rig.Drafted);
        second.Should().BeEmpty();
        KeyOf((await ReadAsync(rig, rig.Drafted)).Draft!, "set").Should().Be("outlet.channels[4].isOn");
    }

    [Fact]
    public async Task The_model_event_lists_the_draft_rewrite_and_it_writes_an_audit_row()
    {
        var rig = await SeedAsync(nameof(The_model_event_lists_the_draft_rewrite_and_it_writes_an_audit_row));
        Guid? eventId;
        await using (var db = Open(rig)) eventId = (await RenumberAsync(db, rig)).EventId;

        await using var check = Open(rig);
        var json = await check.Database.SqlQueryRaw<string>("SELECT rewrites::text AS \"Value\" FROM core.device_model_events WHERE id = {0}", eventId!.Value)
            .SingleAsync();
        var rewrites = JsonNode.Parse(json)!.AsArray().Select(item => item!.AsObject()).ToList();
        var draft = rewrites.Should().ContainSingle(item => item["objectType"]!.GetValue<string>() == "workflow").Subject;
        draft["objectId"]!.GetValue<string>().Should().Be(rig.Drafted.ToString());
        draft["oldReference"]!.GetValue<string>().Should().StartWith("draft:").And.Contain("outlet.channels[3].isOn");
        draft["newReference"]!.GetValue<string>().Should().StartWith("draft:").And.Contain("outlet.channels[4].isOn");
        rewrites.Should().ContainSingle(item => item["objectType"]!.GetValue<string>() == "automation", "the trigger moved with the draft");
        (await check.AuditEntries.CountAsync(item => item.EventType == ChannelRenumberRewrite.AuditEventType && item.Scope == "workflow")).Should().Be(1);
    }

    [Fact]
    public async Task A_failure_after_the_rewrites_rolls_the_draft_back_with_the_descriptor()
    {
        var rig = await SeedAsync(nameof(A_failure_after_the_rewrites_rolls_the_draft_back_with_the_descriptor));
        await using (var db = Open(rig))
        {
            db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), Guid.NewGuid(), "outlet.channels", 9, "Orphan"));

            var act = () => RenumberAsync(db, rig);

            await act.Should().ThrowAsync<DbUpdateException>();
        }

        KeyOf((await ReadAsync(rig, rig.Drafted)).Draft!, "set").Should().Be("outlet.channels[3].isOn");
        await using var check = Open(rig);
        (await check.DeviceModelEvents.CountAsync(item => item.DeviceId == rig.DeviceId)).Should().Be(0);
    }

    private static string WorkflowTable(ReeveDbContext model)
    {
        var workflows = model.WorkflowStore().Model.FindEntityType(typeof(Workflow))!;
        return workflows.GetSchema() is { } schema ? $"\"{schema}\".\"{workflows.GetTableName()}\"" : $"\"{workflows.GetTableName()}\"";
    }

    private static async Task<AutomationLockProbe.Held> HoldWorkflowRowAsync(Rig rig, Guid workflowId)
    {
        var holder = Open(rig);
        var transaction = await holder.Database.BeginTransactionAsync();
        var workflows = holder.WorkflowStore().Model.FindEntityType(typeof(Workflow))!;
        var table = StoreObjectIdentifier.Table(workflows.GetTableName()!, workflows.GetSchema());
        var column = workflows.FindProperty(nameof(Workflow.Id))!.GetColumnName(table);
        var sql = $"SELECT 1 FROM {WorkflowTable(holder)} WHERE \"{column}\" = {{0}} FOR UPDATE";
        await holder.Database.ExecuteSqlRawAsync(sql, workflowId);
        return new AutomationLockProbe.Held(holder, transaction);
    }

    [Fact]
    public async Task An_operator_edit_committed_while_the_gate_waits_for_the_workflow_row_survives_the_rewrite()
    {
        var rig = await SeedAsync(nameof(An_operator_edit_committed_while_the_gate_waits_for_the_workflow_row_survives_the_rewrite));
        await using var save = await HoldWorkflowRowAsync(rig, rig.Drafted);
        await using var db = Open(rig);

        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse("the gate waits for the workflow row the operator's save holds");
        await using (var editor = Open(rig))
        {
            var draftId = (await ReadAsync(rig, rig.Drafted)).DraftId!.Value;
            var edited = SeededWorkflow.WellFormed(Definition(rig.DeviceId, 3, value: true));
            await editor.WorkflowStore().WorkflowVersions.Where(item => item.Id == draftId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.DefinitionJson, edited));
        }
        await save.ReleaseAsync();

        await apply.WaitAsync(Bound);
        var after = await ReadAsync(rig, rig.Drafted);
        KeyOf(after.Draft!, "set").Should().Be("outlet.channels[4].isOn");
        ConfigOf(after.Draft!, "set")["Value"]!.GetValue<bool>().Should().BeTrue("the draft the gate rewrote is the one the operator saved");
    }

    [Fact]
    public async Task The_gate_holds_the_automation_rows_while_it_waits_for_a_workflow_row()
    {
        var rig = await SeedAsync(nameof(The_gate_holds_the_automation_rows_while_it_waits_for_a_workflow_row));
        await using var save = await HoldWorkflowRowAsync(rig, rig.Drafted);
        await using var db = Open(rig);

        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse();
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "automation.automations", rig.Automation))
            .Should().BeFalse("automation rows lock before workflow rows, as every other writer takes them");
        (await DeviceRowAllowsKeyShareAsync(rig))
            .Should().BeTrue("the device row is held with NO KEY UPDATE, so a scan's finding insert does not wait");
        await save.ReleaseAsync();
        await apply.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_draft_rewrite_that_races_a_folder_deletion_completes_with_the_draft_at_the_root()
    {
        var rig = await SeedAsync(nameof(A_draft_rewrite_that_races_a_folder_deletion_completes_with_the_draft_at_the_root));
        var folder = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, rig.User, Now);
        await using (var seed = Open(rig))
        {
            seed.AutomationFolders.Add(folder);
            await seed.SaveChangesAsync();
            var automation = await seed.Automations.SingleAsync(item => item.Id == rig.Automation);
            automation.Update(automation.Name, automation.Description, automation.WorkflowId, automation.InputParametersJson, Now, folder.Id);
            await seed.SaveChangesAsync();
            await seed.WorkflowStore().Database.ExecuteSqlAsync(
                $"UPDATE automation.workflows SET host_metadata = jsonb_build_object('folderId', {folder.Id.ToString("D")}) WHERE id = {rig.Drafted}");
        }

        await using var save = await HoldWorkflowRowAsync(rig, rig.Drafted);
        await using var db = Open(rig);
        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);
        await using var deleteDb = Open(rig);
        var delete = new Reeve.Infrastructure.Automations.AutomationFolderService(deleteDb, deleteDb.WorkflowStore(), WorkflowContextForTests.TransactionFor(deleteDb), new TestClock(Now), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>())
            .DeleteFolderAsync(rig.User, folder.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, delete, waiters: 2);
        await save.ReleaseAsync();

        await apply.WaitAsync(Bound);
        await delete.WaitAsync(Bound);
        var after = await ReadAsync(rig, rig.Drafted);
        KeyOf(after.Draft!, "set").Should().Be("outlet.channels[4].isOn");
        await using var check = Open(rig);
        (await check.AutomationFolders.AnyAsync(item => item.Id == folder.Id)).Should().BeFalse();
        (await check.WorkflowStore().Workflows.AsNoTracking().SingleAsync(item => item.Id == rig.Drafted)).HostMetadata.Should().BeNull();
    }

    private static async Task<bool> DeviceRowAllowsKeyShareAsync(Rig rig)
    {
        await using var probe = Open(rig);
        await using var transaction = await probe.Database.BeginTransactionAsync();
        try
        {
            await probe.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {rig.DeviceId} FOR KEY SHARE NOWAIT");
            return true;
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }

    [Fact]
    public async Task The_gate_holds_no_device_row_while_it_waits_for_a_workflow_advisory_lock()
    {
        var rig = await SeedAsync(nameof(The_gate_holds_no_device_row_while_it_waits_for_a_workflow_advisory_lock));
        await using var holder = Open(rig);
        await using var hold = await holder.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(holder, [rig.Drafted], CancellationToken.None);
        await using var db = Open(rig);

        var apply = RenumberAsync(db, rig);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(rig.Name, apply);

        apply.IsCompleted.Should().BeFalse("a scan or an operator write holds the workflow advisory lock");
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "core.logical_devices", rig.DeviceId))
            .Should().BeTrue("advisory locks rank above the device row");
        (await AutomationLockProbe.RowIsFreeAsync(rig.Name, "automation.automations", rig.Automation))
            .Should().BeTrue("and above the automation rows");
        await hold.CommitAsync();
        await apply.WaitAsync(Bound);
        KeyOf((await ReadAsync(rig, rig.Drafted)).Draft!, "set").Should().Be("outlet.channels[4].isOn");
    }

    [Fact]
    public async Task A_draft_that_gains_the_device_while_the_gate_is_locking_is_left_for_the_operator()
    {
        var rig = await SeedAsync(nameof(A_draft_that_gains_the_device_while_the_gate_is_locking_is_left_for_the_operator));
        var workflowLock = DeviceModelAdvisoryLocks.WorkflowKey(rig.Drafted);
        using var park = new AdvisoryLockWatch(key => key.Equals(workflowLock));
        await using var db = Open(rig);
        var apply = park.RunAsync(() => RenumberAsync(db, rig));
        await park.Parked.WaitAsync(Bound);
        Guid late;
        await using (var other = Open(rig))
            late = (await SeedWorkflowAsync(other, rig.User, "Late", Definition(rig.DeviceId, 3), Definition(rig.DeviceId, 3))).Id;
        park.Release();

        await apply.WaitAsync(Bound);

        KeyOf((await ReadAsync(rig, late)).Draft!, "set").Should().Be("outlet.channels[3].isOn", "its row was not locked, so it was not written");
        KeyOf((await ReadAsync(rig, rig.Drafted)).Draft!, "set").Should().Be("outlet.channels[4].isOn");
    }

    private static object Literal(object value) => new { type = "literal", literalValue = value };

    private static object TargetOf(Guid device, int number) => new { deviceId = device.ToString("D"), key = $"outlet.channels[{number}].isOn" };

    private static string PropertyDefinition(Guid device, int number, Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "__workflow_input__", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "set", blockTypeId = "SetProperty", position = new { x = 0, y = 0 }, configuration = new { }, typeArguments = new { T = "Boolean" } },
            new { id = "call", blockTypeId = "SubWorkflow", position = new { x = 0, y = 0 }, configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = new object[]
        {
            new { id = "e1", sourceNodeId = "__workflow_input__", targetNodeId = "set",
                mappings = new Dictionary<string, object> { ["Target"] = Literal(TargetOf(device, number)), ["Value"] = Literal(true) } },
            new { id = "e2", sourceNodeId = "__workflow_input__", targetNodeId = "call",
                mappings = new Dictionary<string, object> { ["Light"] = Literal(TargetOf(device, number)) } },
        },
    });

    private static JsonNode LiteralOn(string definition, string edgeId, string input) => JsonNode.Parse(definition)!["edges"]!.AsArray()
        .Single(edge => edge!["id"]!.GetValue<string>() == edgeId)!["mappings"]![input]!["literalValue"]!;

    [Fact]
    public async Task A_drafts_property_literals_move_to_the_new_channel_number_and_each_move_is_recorded()
    {
        var rig = await SeedAsync(nameof(A_drafts_property_literals_move_to_the_new_channel_number_and_each_move_is_recorded));
        Guid workflowId;
        await using (var seed = Open(rig))
            workflowId = (await SeedWorkflowAsync(seed, rig.User, "Property literals", PropertyDefinition(rig.DeviceId, 3, rig.Unrelated),
                PropertyDefinition(rig.DeviceId, 3, rig.Unrelated))).Id;

        await using (var db = Open(rig)) await RenumberAsync(db, rig);

        var after = await ReadAsync(rig, workflowId);
        JsonNode.DeepEquals(LiteralOn(after.Draft!, "e1", "Target"), JsonSerializer.SerializeToNode(TargetOf(rig.DeviceId, 4))).Should().BeTrue();
        LiteralOn(after.Draft!, "e1", "Value").GetValue<bool>().Should().BeTrue();
        JsonNode.DeepEquals(LiteralOn(after.Draft!, "e2", "Light"), JsonSerializer.SerializeToNode(TargetOf(rig.DeviceId, 4))).Should().BeTrue();
        LiteralOn(after.Current!, "e1", "Target")["key"]!.GetValue<string>().Should().Be("outlet.channels[3].isOn", "a published version is never rewritten");
        await using var check = Open(rig);
        var audits = await check.AuditEntries.AsNoTracking()
            .Where(item => item.EventType == ChannelRenumberRewrite.AuditEventType && item.Scope == "workflow").Select(item => item.MetadataJson).ToListAsync();
        audits.Should().Contain(details => details!.Contains(workflowId.ToString()) && details.Contains("draft:node:set:outlet.channels[3].isOn")
            && details.Contains("draft:node:set:outlet.channels[4].isOn"));
        audits.Should().Contain(details => details!.Contains(workflowId.ToString()) && details.Contains("draft:node:call:input:Light:outlet.channels[3].isOn"));
    }

    [Fact]
    public async Task A_property_binding_on_the_old_number_is_not_rewritten_and_gets_the_renumbered_finding()
    {
        var rig = await SeedAsync(nameof(A_property_binding_on_the_old_number_is_not_rewritten_and_gets_the_renumbered_finding));
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "set", blockTypeId = "SetProperty" } },
            edges = new object[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set",
                mappings = new[] { new { sourceOutput = "light", targetInput = "Target" } } } },
        });
        var binding = JsonSerializer.Serialize(new { light = TargetOf(rig.DeviceId, 3) });
        Guid automationId;
        await using (var seed = Open(rig))
        {
            var workflow = SeededWorkflow.New(Guid.NewGuid(), "Bound property", null, definition,
                """[{"name":"light","displayName":"Light","type":"Property<Boolean>","isRequired":true}]""", null, true, rig.User, Now, null);
            await seed.SeedWorkflowAsync(workflow);
            var automation = new Automation(Guid.NewGuid(), $"Bound-{Guid.NewGuid():N}", null, workflow.Id, binding, true, false, rig.User, Now);
            seed.Automations.Add(automation);
            await seed.SaveChangesAsync();
            automationId = automation.Id;
        }

        await using (var db = Open(rig)) await RenumberAsync(db, rig);
        await DrainWorkerAsync(rig);

        await using var check = Open(rig);
        (await check.Automations.AsNoTracking().SingleAsync(item => item.Id == automationId)).InputParametersJson.Should().Be(binding);
        var finding = await check.DeviceModelFindings.AsNoTracking()
            .SingleAsync(item => item.ClearedAtUtc == null && item.ObjectType == "automation" && item.ObjectId == automationId);
        finding.Code.Should().Be(DeviceModelFindingCodes.ChannelRenumbered);
        finding.Reference.Should().Be("input:light:outlet.channels[3].isOn");
    }
}

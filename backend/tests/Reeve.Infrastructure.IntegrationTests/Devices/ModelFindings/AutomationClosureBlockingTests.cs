#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Locks;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class AutomationClosureBlockingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private static string Calls(params Guid[] callees) => JsonSerializer.Serialize(new
    {
        nodes = callees.Select((callee, index) => new
        {
            id = $"call{index}",
            blockTypeId = "SubWorkflow",
            configuration = new { WorkflowId = callee.ToString() },
        }).ToArray(),
        edges = Array.Empty<object>(),
    });

    private sealed record Stage(string DbName, ReeveDbContext Db, Guid UserId, Guid Device) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Stage> ArrangeAsync(string test)
    {
        var dbName = $"{test}-{Guid.NewGuid():N}";
        var db = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        return new Stage(dbName, db, userId, await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn"));
    }

    private static async Task<Guid> WorkflowAsync(Stage stage, string definition = "{}", Guid? id = null)
    {
        var workflowId = id ?? Guid.NewGuid();
        await stage.Db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, $"WF-{workflowId:N}", null, definition, null, null, true, stage.UserId, Now, null));
        return workflowId;
    }

    private static async Task<Automation> AutomationAsync(Stage stage, Guid workflowId)
    {
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, workflowId, null, true, false, stage.UserId, Now);
        stage.Db.Automations.Add(automation);
        await stage.Db.SaveChangesAsync();
        return automation;
    }

    private sealed record Chain(Guid Grandchild, Guid Child, Guid Parent, Automation OfParent, Automation OfChild, Automation Unrelated);

    private static async Task<Chain> ChainAsync(Stage stage)
    {
        var grandchild = await WorkflowAsync(stage);
        var child = await WorkflowAsync(stage, Calls(grandchild));
        var parent = await WorkflowAsync(stage, Calls(child));
        var unrelated = await WorkflowAsync(stage);
        return new Chain(grandchild, child, parent, await AutomationAsync(stage, parent), await AutomationAsync(stage, child), await AutomationAsync(stage, unrelated));
    }

    private static Task<DeviceModelReconcileResult> RaiseAsync(Stage stage, Guid workflowId, ModelScanKind kind = ModelScanKind.JobTableRow) =>
        RaiseOnAsync(stage.Db, stage.Device, workflowId, kind);

    private static Task<DeviceModelReconcileResult> RaiseOnAsync(ReeveDbContext db, Guid device, Guid workflowId, ModelScanKind kind = ModelScanKind.JobTableRow) =>
        new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(),
                [new DeviceModelFindingProposal(new DeviceReference("workflow", workflowId, "node:n1:light.x", device, "light.x", null, null,
                    DeviceReferenceKind.StateRead), "device.capability.missing", FindingSeverity.Error, "Missing")],
                ScanScope.References)), null, Now, CancellationToken.None, kind);

    private static Task<DeviceModelReconcileResult> RaiseWithAsync(ReeveDbContext db, Guid device, Guid workflowId, string message, DateTimeOffset at) =>
        new EfDeviceModelFindingStore(db).ReconcileDeviceAsync(device, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(),
                [new DeviceModelFindingProposal(new DeviceReference("workflow", workflowId, "node:n1:light.x", device, "light.x", null, null,
                    DeviceReferenceKind.StateRead), "device.capability.missing", FindingSeverity.Error, message)],
                ScanScope.References)), null, at, CancellationToken.None, ModelScanKind.JobTableRow);

    private static Task<DeviceModelReconcileResult> ClearAsync(Stage stage, ModelScanKind kind = ModelScanKind.JobTableRow) =>
        new EfDeviceModelFindingStore(stage.Db).ReconcileDeviceAsync(stage.Device, (_, _) => Task.FromResult(
            new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(), [], ScanScope.Complete)),
            null, Now, CancellationToken.None, kind);

    private static async Task<Automation> StoredAsync(Stage stage, Automation automation)
    {
        await using var check = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        return await check.Automations.AsNoTracking().SingleAsync(item => item.Id == automation.Id);
    }

    private static AutomationService ServiceOver(ReeveDbContext db)
    {
        var registry = new TriggerPluginRegistry([], []);
        return new AutomationService(db, WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), registry, TestTriggerConfigProtector.For(registry), new TriggerStateConditionRegistry([]), modelRevalidator: Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>());
    }

    [Fact]
    public async Task An_error_on_a_grandchild_workflow_disables_the_grandparents_automation_and_every_other_automation_that_reaches_it()
    {
        await using var stage = await ArrangeAsync(nameof(An_error_on_a_grandchild_workflow_disables_the_grandparents_automation_and_every_other_automation_that_reaches_it));
        var chain = await ChainAsync(stage);

        var result = await RaiseAsync(stage, chain.Grandchild);

        result.Disabled.Select(item => item.Id).Should().BeEquivalentTo([chain.OfParent.Id, chain.OfChild.Id]);
        result.Disabled.Should().NotBeEmpty().And.OnlyContain(item => item.Detail == "Missing", "the cause is the finding that blocks it, reached through the closure");
        foreach (var automation in new[] { chain.OfParent, chain.OfChild })
        {
            var stored = await StoredAsync(stage, automation);
            (stored.IsEnabled, stored.DisabledReason, stored.ModelResumeEligible, stored.DisabledDetail).Should().Be((false, AutomationDisabledReasons.DeviceModel, true, "Missing"));
        }
    }

    [Fact]
    public async Task The_recorded_cause_is_the_oldest_blocking_finding_and_follows_it_when_that_one_clears()
    {
        await using var stage = await ArrangeAsync(nameof(The_recorded_cause_is_the_oldest_blocking_finding_and_follows_it_when_that_one_clears));
        var workflow = await WorkflowAsync(stage);
        var automation = await AutomationAsync(stage, workflow);
        var second = await ModelFindingSaveScanTests.SeedDeviceAsync(stage.Db, "light.isOn");

        var first = await RaiseWithAsync(stage.Db, stage.Device, workflow, "Capability 'light.x' of device 'Hallway' is no longer declared.", Now);
        first.Disabled.Single().Detail.Should().Be("Capability 'light.x' of device 'Hallway' is no longer declared.");
        await RaiseWithAsync(stage.Db, second, workflow, "Capability 'light.x' of device 'Porch' is no longer declared.", Now.AddMinutes(1));
        (await StoredAsync(stage, automation)).DisabledDetail.Should().Be("Capability 'light.x' of device 'Hallway' is no longer declared (and 1 more).");

        await ClearAsync(stage);

        var stored = await StoredAsync(stage, automation);
        (stored.IsEnabled, stored.DisabledReason, stored.DisabledDetail).Should().Be((false, AutomationDisabledReasons.DeviceModel,
            "Capability 'light.x' of device 'Porch' is no longer declared."));
    }

    [Fact]
    public async Task An_automation_whose_closure_does_not_hold_the_workflow_is_left_untouched()
    {
        await using var stage = await ArrangeAsync(nameof(An_automation_whose_closure_does_not_hold_the_workflow_is_left_untouched));
        var chain = await ChainAsync(stage);

        await RaiseAsync(stage, chain.Grandchild);
        await ClearAsync(stage, ModelScanKind.Other);

        var stored = await StoredAsync(stage, chain.Unrelated);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc, stored.UpdatedAtUtc).Should().Be((true, null, null, chain.Unrelated.UpdatedAtUtc));
        var counts = await AutomationModelBlock.CountAsync(stage.Db, [chain.Unrelated.Id], CancellationToken.None);
        counts.GetValueOrDefault(chain.Unrelated.Id).Should().Be(0);
    }

    [Fact]
    public async Task The_count_the_query_and_the_enable_refusal_all_see_an_error_on_a_workflow_in_the_closure()
    {
        await using var stage = await ArrangeAsync(nameof(The_count_the_query_and_the_enable_refusal_all_see_an_error_on_a_workflow_in_the_closure));
        var chain = await ChainAsync(stage);
        await RaiseAsync(stage, chain.Grandchild);
        Guid[] ids = [chain.OfParent.Id, chain.OfChild.Id, chain.Unrelated.Id];

        var counts = await AutomationModelBlock.CountAsync(stage.Db, ids, CancellationToken.None);
        var queried = await new EfDeviceModelFindingQuery(stage.Db, stage.Db.WorkflowStore()).CountOpenErrorsByObjectAsync("automation", ids, CancellationToken.None);
        var enable = () => ServiceOver(stage.Db).SetEnabledAsync(stage.UserId, chain.OfParent.Id, true);

        counts.GetValueOrDefault(chain.OfParent.Id).Should().Be(1);
        counts.GetValueOrDefault(chain.OfChild.Id).Should().Be(1);
        counts.Should().NotContainKey(chain.Unrelated.Id);
        queried.Should().BeEquivalentTo(counts);
        (await AutomationModelBlock.IsBlockedAsync(stage.Db, chain.OfParent.Id, CancellationToken.None)).Should().BeTrue();
        await enable.Should().ThrowAsync<AutomationBlockedByDeviceModelException>();
        (await StoredAsync(stage, chain.OfParent)).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Clearing_the_grandchilds_error_releases_the_automation_and_resumes_it_after_a_model_event_scan()
    {
        await using var stage = await ArrangeAsync(nameof(Clearing_the_grandchilds_error_releases_the_automation_and_resumes_it_after_a_model_event_scan));
        var chain = await ChainAsync(stage);
        await RaiseAsync(stage, chain.Grandchild);

        var cleared = await ClearAsync(stage);

        cleared.Resumed.Select(item => item.Id).Should().BeEquivalentTo([chain.OfParent.Id, chain.OfChild.Id]);
        var stored = await StoredAsync(stage, chain.OfParent);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc, stored.ModelResumeEligible).Should().Be((true, null, null, false));
        (await AutomationModelBlock.IsBlockedAsync(stage.Db, chain.OfParent.Id, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Clearing_the_grandchilds_error_in_an_object_scan_releases_the_automation_without_resuming_it()
    {
        await using var stage = await ArrangeAsync(nameof(Clearing_the_grandchilds_error_in_an_object_scan_releases_the_automation_without_resuming_it));
        var chain = await ChainAsync(stage);
        await RaiseAsync(stage, chain.Grandchild);

        var cleared = await ClearAsync(stage, ModelScanKind.Other);

        cleared.Resumed.Should().BeEmpty();
        var stored = await StoredAsync(stage, chain.OfParent);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc).Should().Be((false, null, null));
        var enabled = await ServiceOver(stage.Db).SetEnabledAsync(stage.UserId, chain.OfParent.Id, true);
        enabled.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("unpublished")]
    public async Task An_error_beyond_a_workflow_that_was_deleted_or_unpublished_no_longer_reaches_the_automation(string how)
    {
        await using var stage = await ArrangeAsync($"{nameof(An_error_beyond_a_workflow_that_was_deleted_or_unpublished_no_longer_reaches_the_automation)}-{how}");
        var grandchild = await WorkflowAsync(stage);
        var middle = await WorkflowAsync(stage, Calls(grandchild));
        var parent = await WorkflowAsync(stage, Calls(middle));
        var automation = await AutomationAsync(stage, parent);
        var workflowDb = stage.Db.WorkflowStore();
        await workflowDb.Database.ExecuteSqlRawAsync("UPDATE automation.workflows SET current_version_id = NULL, draft_version_id = NULL WHERE id = {0}", middle);
        if (how == "deleted")
        {
            await workflowDb.Database.ExecuteSqlRawAsync("DELETE FROM automation.workflow_versions WHERE workflow_id = {0}", middle);
            await workflowDb.Database.ExecuteSqlRawAsync("DELETE FROM automation.workflows WHERE id = {0}", middle);
        }
        stage.Db.ChangeTracker.Clear();

        var result = await RaiseAsync(stage, grandchild);

        result.Disabled.Should().BeEmpty();
        (await StoredAsync(stage, automation)).IsEnabled.Should().BeTrue();
        (await AutomationModelBlock.IsBlockedAsync(stage.Db, automation.Id, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_cycle_through_the_workflow_ends_and_counts_the_error_once()
    {
        await using var stage = await ArrangeAsync(nameof(A_cycle_through_the_workflow_ends_and_counts_the_error_once));
        var parentId = Guid.NewGuid();
        var grandchild = await WorkflowAsync(stage, Calls(parentId));
        var child = await WorkflowAsync(stage, Calls(grandchild, grandchild));
        await WorkflowAsync(stage, Calls(child, parentId), parentId);
        var automation = await AutomationAsync(stage, parentId);

        var result = await RaiseAsync(stage, grandchild);

        result.Disabled.Should().ContainSingle().Which.Id.Should().Be(automation.Id);
        (await AutomationModelBlock.CountAsync(stage.Db, [automation.Id], CancellationToken.None)).GetValueOrDefault(automation.Id).Should().Be(1);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task A_workflow_reaches_the_automation_only_within_the_engines_call_depth(int depth, bool blocks)
    {
        await using var stage = await ArrangeAsync($"{nameof(A_workflow_reaches_the_automation_only_within_the_engines_call_depth)}-{depth}");
        var ids = Enumerable.Range(0, 13).Select(_ => Guid.NewGuid()).ToArray();
        for (var level = 12; level >= 0; level--)
            await WorkflowAsync(stage, level == 12 ? "{}" : Calls(ids[level + 1]), ids[level]);
        var automation = await AutomationAsync(stage, ids[0]);

        await RaiseAsync(stage, ids[depth]);

        (await AutomationModelBlock.IsBlockedAsync(stage.Db, automation.Id, CancellationToken.None)).Should().Be(blocks);
        (await StoredAsync(stage, automation)).IsEnabled.Should().Be(!blocks);
    }

    private static DeviceModelRevalidator RevalidatorOver(ReeveDbContext db, IDeviceModelAlerts alerts)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new DeviceModelRevalidator(new EfDeviceModelFindingStore(db), [], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), NullLogger<DeviceModelRevalidator>.Instance, alerts);
    }

    private static Task PublishTextAsync(ReeveDbContext db, Guid workflowId, string definition) =>
        db.Database.ExecuteSqlRawAsync(
            "UPDATE automation.workflow_versions v SET definition_json = CAST({0} AS jsonb) FROM automation.workflows w WHERE w.current_version_id = v.id AND w.id = {1}",
            definition, workflowId);

    private static async Task DeleteWorkflowRowsAsync(ReeveDbContext db, Guid workflowId)
    {
        await db.Database.ExecuteSqlRawAsync("UPDATE automation.workflows SET current_version_id = NULL, draft_version_id = NULL WHERE id = {0}", workflowId);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM automation.workflow_versions WHERE workflow_id = {0}", workflowId);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM automation.workflows WHERE id = {0}", workflowId);
        db.ChangeTracker.Clear();
    }

    private static Task<int> ResumedAuditRowsAsync(Stage stage) =>
        stage.Db.AuditEntries.CountAsync(entry => entry.EventType == "automation.resumed");

    [Fact]
    public async Task Publishing_a_call_to_a_workflow_with_an_open_error_disables_an_automation_no_scan_reaches()
    {
        await using var stage = await ArrangeAsync(nameof(Publishing_a_call_to_a_workflow_with_an_open_error_disables_an_automation_no_scan_reaches));
        var grandchild = await WorkflowAsync(stage);
        var middle = await WorkflowAsync(stage);
        var automation = await AutomationAsync(stage, await WorkflowAsync(stage, Calls(middle)));
        await RaiseAsync(stage, grandchild);
        (await StoredAsync(stage, automation)).IsEnabled.Should().BeTrue("the error is not in its closure yet");
        var alerts = Substitute.For<IDeviceModelAlerts>();

        await PublishTextAsync(stage.Db, middle, Calls(grandchild));
        await WorkflowPublishModelRescanner.RescanDependentsAsync(stage.Db, RevalidatorOver(stage.Db, alerts), middle, CancellationToken.None);

        var stored = await StoredAsync(stage, automation);
        (stored.IsEnabled, stored.DisabledReason).Should().Be((false, AutomationDisabledReasons.DeviceModel));
        (await AutomationModelBlock.IsBlockedAsync(stage.Db, automation.Id, CancellationToken.None)).Should().BeTrue();
        await alerts.Received(1).AutomationsDisabledAsync(Arg.Is<IEnumerable<DisabledAutomation>>(list => list.Select(item => item.Id).SequenceEqual(new[] { automation.Id })),
            AutomationDisabledReasons.DeviceModel, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Publishing_a_version_without_the_call_releases_the_automation_and_does_not_resume_it()
    {
        await using var stage = await ArrangeAsync(nameof(Publishing_a_version_without_the_call_releases_the_automation_and_does_not_resume_it));
        var chain = await ChainAsync(stage);
        await RaiseAsync(stage, chain.Grandchild);
        (await StoredAsync(stage, chain.OfParent)).IsEnabled.Should().BeFalse();

        await PublishTextAsync(stage.Db, chain.Child, "{}");
        await WorkflowPublishModelRescanner.RescanDependentsAsync(stage.Db, RevalidatorOver(stage.Db, Substitute.For<IDeviceModelAlerts>()), chain.Child, CancellationToken.None);

        var stored = await StoredAsync(stage, chain.OfParent);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc).Should().Be((false, null, null));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
        (await ServiceOver(stage.Db).SetEnabledAsync(stage.UserId, chain.OfParent.Id, true)).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_the_middle_workflow_releases_the_automation_it_was_blocking_without_resuming_it()
    {
        await using var stage = await ArrangeAsync(nameof(Deleting_the_middle_workflow_releases_the_automation_it_was_blocking_without_resuming_it));
        var grandchild = await WorkflowAsync(stage);
        var middle = await WorkflowAsync(stage, Calls(grandchild));
        var automation = await AutomationAsync(stage, await WorkflowAsync(stage, Calls(middle)));
        await RaiseAsync(stage, grandchild);
        (await StoredAsync(stage, automation)).IsEnabled.Should().BeFalse();

        await DeleteWorkflowRowsAsync(stage.Db, middle);
        await RevalidatorOver(stage.Db, Substitute.For<IDeviceModelAlerts>()).ReapplyBlockingAsync(middle, CancellationToken.None);

        var stored = await StoredAsync(stage, automation);
        (stored.IsEnabled, stored.DisabledReason, stored.ModelDisabledAtUtc).Should().Be((false, null, null));
        (await ResumedAuditRowsAsync(stage)).Should().Be(0);
    }

    [Fact]
    public async Task A_workflow_change_leaves_an_automation_whose_closure_does_not_hold_it_untouched()
    {
        await using var stage = await ArrangeAsync(nameof(A_workflow_change_leaves_an_automation_whose_closure_does_not_hold_it_untouched));
        var chain = await ChainAsync(stage);
        var before = (await StoredAsync(stage, chain.Unrelated)).UpdatedAtUtc;

        await RevalidatorOver(stage.Db, Substitute.For<IDeviceModelAlerts>()).ReapplyBlockingAsync(chain.Grandchild, CancellationToken.None);

        var stored = await StoredAsync(stage, chain.Unrelated);
        (stored.IsEnabled, stored.UpdatedAtUtc).Should().Be((true, before));
    }

    [Fact]
    public async Task The_automations_findings_list_holds_Errors_of_called_workflows_and_only_Warnings_of_its_own()
    {
        await using var stage = await ArrangeAsync(nameof(The_automations_findings_list_holds_Errors_of_called_workflows_and_only_Warnings_of_its_own));
        var chain = await ChainAsync(stage);
        await RaiseAsync(stage, chain.Grandchild);
        stage.Db.DeviceModelFindings.AddRange(
            new DeviceModelFinding(Guid.NewGuid(), stage.Device, "workflow", chain.Child, "node:n2:light.y", "device.capability.missing", "Missing", FindingSeverity.Warning, null, Now),
            new DeviceModelFinding(Guid.NewGuid(), stage.Device, "workflow", chain.Parent, "node:n3:light.z", "device.capability.missing", "Missing", FindingSeverity.Warning, null, Now));
        await stage.Db.SaveChangesAsync();

        var listed = await new EfDeviceModelFindingQuery(stage.Db, stage.Db.WorkflowStore()).ReadForObjectAsync("automation", chain.OfParent.Id, CancellationToken.None);

        listed.Select(finding => (finding.ObjectId, finding.Severity)).Should().BeEquivalentTo(
            [(chain.Grandchild, FindingSeverity.Error), (chain.Parent, FindingSeverity.Warning)]);
    }

    [Fact]
    public async Task The_part_of_the_count_a_device_scan_can_clear_is_the_errors_on_that_device_through_the_closure()
    {
        await using var stage = await ArrangeAsync(nameof(The_part_of_the_count_a_device_scan_can_clear_is_the_errors_on_that_device_through_the_closure));
        var chain = await ChainAsync(stage);
        var other = await ModelFindingSaveScanTests.SeedDeviceAsync(stage.Db, "light.isOn");
        await RaiseAsync(stage, chain.Grandchild);
        await RaiseOnAsync(stage.Db, other, chain.Grandchild);

        var all = await AutomationModelBlock.CountAsync(stage.Db, [chain.OfParent.Id], CancellationToken.None);
        var onFirst = await AutomationModelBlock.CountOnDeviceAsync(stage.Db, stage.Device, [chain.OfParent.Id], CancellationToken.None);
        var onOther = await AutomationModelBlock.CountOnDeviceAsync(stage.Db, other, [chain.OfParent.Id], CancellationToken.None);

        (all[chain.OfParent.Id], onFirst[chain.OfParent.Id], onOther[chain.OfParent.Id]).Should().Be((2, 1, 1));
    }

    [Fact]
    public async Task Creating_an_automation_on_a_caller_waits_for_a_scan_writing_an_Error_on_the_called_workflow()
    {
        await using var stage = await ArrangeAsync(nameof(Creating_an_automation_on_a_caller_waits_for_a_scan_writing_an_Error_on_the_called_workflow));
        var called = await WorkflowAsync(stage);
        var caller = await WorkflowAsync(stage, Calls(called));
        var scanGate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, scanGate);
        var scan = Task.Run(() => RaiseOnAsync(scanDb, stage.Device, called));
        await scanGate.ReachedBy(scan);

        await using var createDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(createDb);
        var create = Task.Run(() => ServiceOver(createDb).CreateAutomationAsync(stage.UserId, new CreateAutomationRequest("Closure create", null, caller, null, null)));
        var first = await Task.WhenAny(create, ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(stage.DbName, pid));
        scanGate.Release.TrySetResult();
        await scan;
        await create;

        first.Should().NotBeSameAs(create, "the create must wait for the called workflow's lock");
        await using var check = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        (await check.Automations.AsNoTracking().SingleAsync(item => item.Name == "Closure create")).IsEnabled.Should().BeFalse("its closure has an open Error");
    }

    [Fact]
    public async Task Rebinding_an_automation_to_a_caller_waits_for_a_scan_writing_an_Error_on_the_called_workflow()
    {
        await using var stage = await ArrangeAsync(nameof(Rebinding_an_automation_to_a_caller_waits_for_a_scan_writing_an_Error_on_the_called_workflow));
        var called = await WorkflowAsync(stage);
        var caller = await WorkflowAsync(stage, Calls(called));
        var automation = await AutomationAsync(stage, await WorkflowAsync(stage));
        var scanGate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, scanGate);
        var scan = Task.Run(() => RaiseOnAsync(scanDb, stage.Device, called));
        await scanGate.ReachedBy(scan);

        await using var updateDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(updateDb);
        var update = Task.Run(() => ServiceOver(updateDb).UpdateAutomationAsync(stage.UserId, automation.Id, new UpdateAutomationRequest(automation.Name, null, caller, null)));
        var first = await Task.WhenAny(update, ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(stage.DbName, pid));
        scanGate.Release.TrySetResult();
        await scan;
        await update;

        first.Should().NotBeSameAs(update, "the rebind must wait for the called workflow's lock");
        (await StoredAsync(stage, automation)).IsEnabled.Should().BeFalse("its new closure has an open Error");
    }

    [Fact]
    public async Task A_publish_that_adds_a_call_waits_for_a_scan_writing_an_Error_on_the_new_callee()
    {
        await using var stage = await ArrangeAsync(nameof(A_publish_that_adds_a_call_waits_for_a_scan_writing_an_Error_on_the_new_callee));
        var called = await WorkflowAsync(stage);
        var caller = await WorkflowAsync(stage);
        var automation = await AutomationAsync(stage, caller);
        var scanGate = new ModelFindingSaveScanTests.CommitGate();
        await using var scanDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, scanGate);
        var scan = Task.Run(() => RaiseOnAsync(scanDb, stage.Device, called));
        await scanGate.ReachedBy(scan);
        await PublishTextAsync(stage.Db, caller, Calls(called));

        await using var applyDb = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        var pid = await ModelFindingSaveScanTests.PinnedPidAsync(applyDb);
        var apply = Task.Run(() => new EfDeviceModelFindingStore(applyDb).ReapplyBlockingAsync(caller, Now, CancellationToken.None));
        var first = await Task.WhenAny(apply, ModelFindingSaveScanTests.WaitingOnAdvisoryLockAsync(stage.DbName, pid));
        scanGate.Release.TrySetResult();
        await scan;
        await apply;

        first.Should().NotBeSameAs(apply, "the re-apply must wait for the new callee's lock");
        (await StoredAsync(stage, automation)).IsEnabled.Should().BeFalse("the new callee has an open Error");
    }

    [Fact]
    public async Task The_closure_is_locked_in_one_ascending_batch_even_when_a_publish_adds_a_lower_callee_meanwhile()
    {
        await using var stage = await ArrangeAsync(nameof(The_closure_is_locked_in_one_ascending_batch_even_when_a_publish_adds_a_lower_callee_meanwhile));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var lower = await WorkflowAsync(stage, id: ids[0]);
        var higher = await WorkflowAsync(stage, id: ids[1]);
        using var recorder = new AdvisoryLockWatch(afterFirstAcquired: () => PublishTextAsync(stage.Db, higher, Calls(lower)));
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var transaction = await db.Database.BeginTransactionAsync();

        await recorder.RunAsync(() => DeviceModelAdvisoryLocks.AcquireClosureOfAsync(db, [higher], CancellationToken.None));

        var locked = recorder.Acquired.Select(key => new[] { lower, higher }.Single(id => DeviceModelAdvisoryLocks.WorkflowKey(id).Equals(key))).ToList();
        locked.Should().Contain(higher);
        locked.Should().BeInAscendingOrder("a second pass for the callee the publish added would take a lower id while a higher one is held");
    }

    [Fact]
    public async Task A_closure_whose_callee_has_the_lower_id_is_locked_callee_first()
    {
        await using var stage = await ArrangeAsync(nameof(A_closure_whose_callee_has_the_lower_id_is_locked_callee_first));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var lower = await WorkflowAsync(stage, id: ids[0]);
        var higher = await WorkflowAsync(stage, Calls(lower), ids[1]);
        using var recorder = new AdvisoryLockWatch();
        await using var db = ModelFindingSaveScanTests.GatedContext(stage.DbName, null);
        await using var transaction = await db.Database.BeginTransactionAsync();

        await recorder.RunAsync(() => DeviceModelAdvisoryLocks.AcquireClosureOfAsync(db, [higher], CancellationToken.None));

        recorder.Acquired.Should().Equal(DeviceModelAdvisoryLocks.WorkflowKey(lower), DeviceModelAdvisoryLocks.WorkflowKey(higher));
    }
}

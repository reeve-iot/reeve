using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowServiceSaveOutcomeTests : IDisposable
{
    private const string RoomInput = "[{\"name\":\"Room\",\"type\":\"String\",\"isRequired\":true}]";
    private const string LevelInput = "[{\"name\":\"Level\",\"type\":\"Number\",\"isRequired\":true}]";
    private const string RoomAsNumberInput = "[{\"name\":\"Room\",\"type\":\"Number\",\"isRequired\":true}]";

    private static readonly CompilationDiagnostic WireUnknown = new(
        "wire-port-unknown", "Port 'Out' is not declared.", "n1", "Out", [new CanvasPathSegment("loop", "Body")]);

    private readonly DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Guid userId = Guid.NewGuid();
    private readonly ReeveDbContext db;
    private readonly Editor.IWorkflowEditor editor = Substitute.For<Editor.IWorkflowEditor>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();
    private readonly IDeviceModelRevalidator modelRevalidator = Substitute.For<IDeviceModelRevalidator>();
    private readonly WorkflowService sut;

    public WorkflowServiceSaveOutcomeTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseDistinctTransactions()
            .Options;
        db = new ReeveDbContext(options);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        var blocks = new WorkflowBlockRegistry([], [], true);
        sut = new WorkflowService(db, db.WorkflowStore(), editor, WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new TriggerPluginRegistry([], []), audit, modelRevalidator, alerts, new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task Creating_a_workflow_revalidates_its_device_model_references()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, RoomInput), Guid.NewGuid(), 1, VersionPublished: true));

        await sut.CreateWorkflowAsync(userId, CreateRequest());

        await modelRevalidator.Received(1).RevalidateObjectAsync("workflow", workflowId, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_create_that_does_not_compile_answers_the_draft_and_its_diagnostics_and_audits_no_version()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflowId, RoomInput)) with { Diagnostics = [WireUnknown] });

        var created = await sut.CreateWorkflowAsync(userId, CreateRequest());

        created.Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile);
        created.VersionPublished.Should().BeFalse();
        created.PublishDeferred.Should().BeFalse();
        created.Workflow.Id.Should().Be(workflowId);
        created.Diagnostics.Should().ContainSingle().Which.Should().BeEquivalentTo(new CompilationDiagnosticResponse(
            "wire-port-unknown", "Port 'Out' is not declared.", "n1", "Out", [new CanvasPathSegmentResponse("loop", "Body")], null));
        AuditedActions().Should().Equal("workflow.created");
    }

    [Fact]
    public async Task A_create_that_publishes_audits_the_workflow_and_its_version()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, RoomInput), Guid.NewGuid(), 1, VersionPublished: true));

        var created = await sut.CreateWorkflowAsync(userId, CreateRequest());

        created.Outcome.Should().Be(WorkflowSaveOutcome.Published);
        created.VersionPublished.Should().BeTrue();
        created.Diagnostics.Should().BeEmpty();
        AuditedActions().Should().Equal("workflow.created", "workflow.version.created");
    }

    [Fact]
    public async Task A_create_passes_the_checkpoint_policy_to_the_library_editor()
    {
        const string policy = "{\"Mode\":\"Heartbeat\",\"HeartbeatSeconds\":60}";
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, null), Guid.NewGuid(), 1, VersionPublished: true));

        await sut.CreateWorkflowAsync(userId, CreateRequest() with { CheckpointPolicyJson = policy });

        await editor.Received(1).CreateAsync(userId,
            Arg.Is<Editor.CreateWorkflowRequest>(request => request.CheckpointPolicyJson == policy),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_passes_the_checkpoint_policy_to_the_library_editor()
    {
        const string policy = "{\"Mode\":\"BeforeNonIdempotentOnly\"}";
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: true));

        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true) with { CheckpointPolicyJson = policy });

        await editor.Received(1).UpdateAsync(userId, workflow.Id,
            Arg.Is<Editor.UpdateWorkflowRequest>(request => request.CheckpointPolicyJson == policy),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_create_whose_publish_faulted_is_refused_as_unfinished_naming_the_stored_draft()
    {
        var workflowId = Guid.NewGuid();
        var result = Unpublished(Response(workflowId, RoomInput)) with { Fault = new TimeoutException("store is away") };
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>()).Returns(result);

        var act = () => sut.CreateWorkflowAsync(userId, CreateRequest());

        var refused = (await act.Should().ThrowAsync<WorkflowSaveNotPublishedException>()).Which;
        refused.Answer.Workflow.Id.Should().Be(workflowId);
        refused.Answer.Outcome.Should().Be(WorkflowSaveOutcome.PublishDeferred);
        refused.Answer.VersionId.Should().Be(result.VersionId!.Value);
        refused.Answer.VersionNumber.Should().Be(result.VersionNumber!.Value);
        refused.Message.Should().NotContain("store is away");
        AuditedActions().Should().Equal("workflow.created");
    }

    [Fact]
    public async Task An_import_answers_the_same_envelope_as_a_create()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflowId, null)) with { Diagnostics = [WireUnknown] });

        var imported = await sut.ImportWorkflowAsync(userId, new WorkflowImportRequest(
            new WorkflowExportDto("1.0", now, "Imported", null, "{\"nodes\":[],\"edges\":[]}", null, null, null, null),
            null, null, null, null));

        imported.Workflow.Id.Should().Be(workflowId);
        imported.VersionPublished.Should().BeFalse();
        imported.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("wire-port-unknown");
    }

    [Fact]
    public async Task An_import_passes_the_checkpoint_policy_to_the_library_editor()
    {
        const string policy = "{\"Mode\":\"EveryBlock\"}";
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, null), Guid.NewGuid(), 1, VersionPublished: true));
        var definition = new WorkflowExportDto(
            "1.0", now, "Imported", null, "{\"nodes\":[],\"edges\":[]}", null, null)
        {
            CheckpointPolicyJson = policy,
        };

        await sut.ImportWorkflowAsync(userId, new WorkflowImportRequest(definition, null, null, null, null));

        await editor.Received(1).CreateAsync(userId,
            Arg.Is<Editor.CreateWorkflowRequest>(request => request.CheckpointPolicyJson == policy),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_single_workflow_export_carries_the_checkpoint_policy()
    {
        const string policy = "{\"Mode\":\"EveryBlock\"}";
        var workflow = await SeedPublishedAsync(RoomInput);
        workflow.SetCheckpointPolicyJson(policy, now);
        await db.WorkflowStore().SaveChangesAsync();

        var exported = await sut.ExportWorkflowAsync(userId, workflow.Id);

        exported.CheckpointPolicyJson.Should().Be(policy);
    }

    [Fact]
    public async Task A_default_save_whose_publish_faulted_is_refused_as_unfinished()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflow.Id, RoomInput)) with { Fault = new TimeoutException("store is away") });

        var act = () => sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        (await act.Should().ThrowAsync<WorkflowSaveNotPublishedException>()).Which.Answer.Outcome
            .Should().Be(WorkflowSaveOutcome.PublishDeferred);
        AuditedActions().Should().Equal(["workflow.updated"], "the save committed, so it is audited before the 503");
    }

    [Fact]
    public async Task A_draft_save_whose_compile_faulted_is_answered_as_the_draft_it_asked_for()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflow.Id, RoomInput)) with { Fault = new TimeoutException("store is away") });

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: false));

        updated.Outcome.Should().Be(WorkflowSaveOutcome.DraftNotJudged);
        updated.VersionPublished.Should().BeFalse();
        updated.Cascade.Should().BeNull();
    }

    [Fact]
    public async Task A_save_whose_publish_committed_and_whose_read_back_failed_answers_Published_not_503()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var versionId = Guid.NewGuid();
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), versionId, 2, VersionPublished: true)
            {
                Fault = new TimeoutException("read-back lost"),
            });

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        updated.Outcome.Should().Be(WorkflowSaveOutcome.Published);
        updated.VersionId.Should().Be(versionId);
        updated.VersionNumber.Should().Be(2);
    }

    [Fact]
    public async Task An_import_whose_publish_faulted_is_refused_as_unfinished_naming_the_stored_draft()
    {
        var workflowId = Guid.NewGuid();
        var result = Unpublished(Response(workflowId, null)) with { Fault = new TimeoutException("store is away") };
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>()).Returns(result);

        var act = () => sut.ImportWorkflowAsync(userId, new WorkflowImportRequest(
            new WorkflowExportDto("1.0", now, "Imported", null, "{\"nodes\":[],\"edges\":[]}", null, null, null, null),
            null, null, null, null));

        var refused = (await act.Should().ThrowAsync<WorkflowSaveNotPublishedException>()).Which;
        refused.Answer.Outcome.Should().Be(WorkflowSaveOutcome.PublishDeferred);
        refused.Answer.VersionId.Should().Be(result.VersionId!.Value);
        AuditedActions().Should().Equal("workflow.imported");
    }

    [Fact]
    public async Task An_import_whose_publish_faulted_still_names_the_secrets_it_left_out()
    {
        var result = Unpublished(Response(Guid.NewGuid(), null)) with
        {
            Fault = new TimeoutException("store is away"),
            DroppedSecrets = [new WorkflowDroppedSecret(string.Empty, "http1", "Headers", "Authorization", null, "masked")],
        };
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>()).Returns(result);

        var act = () => sut.ImportWorkflowAsync(userId, ImportRequest());

        var refused = (await act.Should().ThrowAsync<WorkflowSaveNotPublishedException>()).Which;
        refused.Answer.DroppedSecrets.Should().BeEquivalentTo([new DroppedWorkflowSecretResponse(string.Empty, "http1", "Headers", "Authorization", null, "masked")]);
    }

    [Theory]
    [InlineData(false, false, WorkflowSaveOutcome.Unchanged)]
    [InlineData(false, true, WorkflowSaveOutcome.Unchanged)]
    [InlineData(true, false, WorkflowSaveOutcome.DraftUnchanged)]
    public async Task A_save_that_wrote_no_text_says_whether_a_draft_it_did_not_compile_stands(
        bool draftStands, bool autoPublish, WorkflowSaveOutcome expected)
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var shown = Response(workflow.Id, RoomInput) with { DraftVersionId = draftStands ? Guid.NewGuid() : null };
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(shown, null, null, VersionPublished: false));

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish));

        updated.Outcome.Should().Be(expected);
        updated.VersionId.Should().BeNull();
        updated.Diagnostics.Should().BeEmpty();
        updated.Cascade.Should().BeNull();
    }

    [Fact]
    public async Task A_clean_looking_draft_save_is_not_claimed_to_compile_unless_its_own_bump_is_the_only_one()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var draftId = Guid.NewGuid();
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput) with { DraftVersionId = draftId }, draftId, 2,
                VersionPublished: false));

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: false));

        updated.Outcome.Should().Be(WorkflowSaveOutcome.DraftNotJudged);
        updated.VersionId.Should().Be(draftId);
    }

    [Fact]
    public async Task A_version_number_a_peer_took_first_is_a_conflict_in_the_library_s_words()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var conflict = new Editor.WorkflowVersionConflictException(workflow.Id, 3);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw conflict);

        var act = () => sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        (await act.Should().ThrowAsync<DuplicateResourceException>()).Which.Message
            .Should().Be($"Version '3' of workflow '{workflow.Id}' was written by somebody else first.");
    }

    [Fact]
    public async Task Publishing_the_draft_of_a_draft_only_workflow_compares_against_the_draft_it_showed()
    {
        var workflow = await SeedDraftOnlyAsync(publishedInputs: RoomAsNumberInput, draftInputs: RoomInput);
        var automation = await SeedAutomationAsync(workflow.Id, "{\"Room\":\"porch\"}");
        var deviceId = Guid.NewGuid();
        modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", workflow.Id, Arg.Any<CancellationToken>()).Returns(new[] { deviceId });
        editor.PublishAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 1, VersionPublished: true));

        await sut.PublishWorkflowAsync(userId, workflow.Id);

        (await EnabledAsync(automation.Id)).Should().BeTrue("the draft declared Room as String, as the published version does");
        await modelRevalidator.Received(1).RevalidateObjectAsync("workflow", workflow.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { deviceId })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_a_workflow_clears_its_model_findings()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var deviceId = Guid.NewGuid();
        modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", workflow.Id, Arg.Any<CancellationToken>()).Returns(new[] { deviceId });
        editor.DeleteAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflow.Id, RoomInput)));

        await sut.DeleteWorkflowAsync(userId, workflow.Id);

        await modelRevalidator.Received(1).RevalidateObjectAsync("workflow", workflow.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { deviceId })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_a_called_workflow_scans_its_callers_after_the_delete_has_committed()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.DeleteAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflow.Id, RoomInput)));

        await sut.DeleteWorkflowAsync(userId, workflow.Id);

        Received.InOrder(() =>
        {
            editor.DeleteAsync(userId, workflow.Id, Arg.Any<CancellationToken>());
            modelRevalidator.RevalidateCallersOfWorkflowAsync(workflow.Id, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_delete_the_library_refuses_scans_no_callers()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.DeleteAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns<Task<Editor.WorkflowEditResult>>(_ => throw new InvalidOperationException("a run is still live"));

        var act = () => sut.DeleteWorkflowAsync(userId, workflow.Id);

        await act.Should().ThrowAsync<Exception>();
        await modelRevalidator.DidNotReceive().RevalidateCallersOfWorkflowAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Updating_a_workflow_scans_the_devices_it_referenced_before_the_write()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var deviceId = Guid.NewGuid();
        modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", workflow.Id, Arg.Any<CancellationToken>()).Returns(new[] { deviceId });
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: true));

        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        await modelRevalidator.Received(1).RevalidateObjectAsync("workflow", workflow.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { deviceId })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_save_stored_as_a_draft_switches_no_automation_off_even_when_its_inputs_differ()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var automation = await SeedAutomationAsync(workflow.Id, "{\"Room\":\"porch\"}");
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(Unpublished(Response(workflow.Id, LevelInput)) with { Diagnostics = [WireUnknown] });

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        updated.VersionPublished.Should().BeFalse();
        updated.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("wire-port-unknown");
        updated.Cascade.Should().BeNull();
        (await EnabledAsync(automation.Id)).Should().BeTrue();
        AuditedActions().Should().Equal("workflow.updated");
    }

    [Fact]
    public async Task Publishing_a_draft_only_workflow_compares_against_the_draft_the_response_showed()
    {
        var workflow = await SeedDraftOnlyAsync(publishedInputs: RoomAsNumberInput, draftInputs: RoomInput);
        var automation = await SeedAutomationAsync(workflow.Id, "{\"Room\":\"porch\"}");
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 1, VersionPublished: true));

        var updated = await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        updated.Cascade.Should().BeNull();
        (await EnabledAsync(automation.Id)).Should().BeTrue();
    }

    private async Task<(Automation Bound, Automation Other)> SeedBoundAndUnboundAutomationsAsync(Guid workflowId)
    {
        var bound = await SeedAutomationAsync(workflowId, "{\"Room\":\"porch\"}");
        var other = await SeedAutomationAsync((await SeedOtherWorkflowAsync()).Id, "{\"Room\":\"hall\"}");
        return (bound, other);
    }

    private async Task<Workflow> SeedOtherWorkflowAsync()
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Other", null, "{}", RoomInput, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        return workflow;
    }

    private async Task AssertOnlyBoundRescannedAsync((Automation Bound, Automation Other) automations)
    {
        await modelRevalidator.Received(1).RevalidateObjectAsync("automation", automations.Bound.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.Count == 0), Arg.Any<CancellationToken>());
        await modelRevalidator.DidNotReceive().RevalidateObjectAsync(Arg.Any<string>(), automations.Other.Id,
            Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Publishing_scans_the_automations_bound_to_the_workflow_and_no_others()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var automations = await SeedBoundAndUnboundAutomationsAsync(workflow.Id);
        editor.PublishAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: true));

        await sut.PublishWorkflowAsync(userId, workflow.Id);

        await AssertOnlyBoundRescannedAsync(automations);
    }

    [Fact]
    public async Task An_update_that_publishes_scans_the_bound_automations_and_a_draft_save_does_not()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var automations = await SeedBoundAndUnboundAutomationsAsync(workflow.Id);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: false));

        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: false));
        await modelRevalidator.DidNotReceive().RevalidateObjectAsync("automation", Arg.Any<Guid>(),
            Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());

        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 3, VersionPublished: true));
        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        await AssertOnlyBoundRescannedAsync(automations);
        await modelRevalidator.Received(1).RevalidateCallersOfWorkflowAsync(workflow.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rolling_back_scans_the_workflow_against_the_devices_it_held_and_then_its_bound_automations()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        var automations = await SeedBoundAndUnboundAutomationsAsync(workflow.Id);
        var deviceId = Guid.NewGuid();
        modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", workflow.Id, Arg.Any<CancellationToken>()).Returns(new[] { deviceId });
        editor.RollbackAsync(userId, workflow.Id, 1, Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 3, VersionPublished: true));

        await sut.RollbackWorkflowAsync(userId, workflow.Id, 1);

        await modelRevalidator.Received(1).RevalidateObjectAsync("workflow", workflow.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { deviceId })), Arg.Any<CancellationToken>());
        await AssertOnlyBoundRescannedAsync(automations);
        await modelRevalidator.Received(1).RevalidateCallersOfWorkflowAsync(workflow.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Publishing_scans_the_callers_of_the_workflow_and_a_draft_save_does_not()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: false));
        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: false));
        await modelRevalidator.DidNotReceive().RevalidateCallersOfWorkflowAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        editor.PublishAsync(userId, workflow.Id, Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 3, VersionPublished: true));
        await sut.PublishWorkflowAsync(userId, workflow.Id);

        await modelRevalidator.Received(1).RevalidateCallersOfWorkflowAsync(workflow.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_create_that_bound_a_reference_audits_the_binding_after_it_committed()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, RoomInput), Guid.NewGuid(), 1, VersionPublished: true)
            {
                BoundReferences = ["ref:vault:app/key#value"],
            });

        await sut.CreateWorkflowAsync(userId, CreateRequest());

        AuditedActions().Should().Equal("workflow.created", "secrets.bind", "workflow.version.created");
        var entry = audit.ReceivedCalls()
            .Select(call => call.GetArguments()[0]).OfType<Reeve.Application.Auditing.AuditEntry>().Single(e => e.Action == "secrets.bind");
        entry.ActorUserId.Should().Be(userId);
        entry.EntityId.Should().Be(workflowId);
        System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Should().Contain("vault:app/key#value");
    }

    [Fact]
    public async Task An_update_that_bound_and_dropped_references_audits_each_of_them_against_the_workflow()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 2, VersionPublished: true)
            {
                BoundReferences = ["ref:vault:app/new1#value", "ref:vault:app/new2#value"],
                DroppedReferences = ["ref:vault:app/old1#value", "ref:vault:app/old2#value"],
            });

        await sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        AuditedActions().Should().Equal(
            "workflow.updated", "secrets.unbind", "secrets.unbind", "secrets.bind", "secrets.bind", "workflow.version.created");
        SecretRows().Should().Equal(
            ("secrets.unbind", workflow.Id, "ref:vault:app/old1#value"),
            ("secrets.unbind", workflow.Id, "ref:vault:app/old2#value"),
            ("secrets.bind", workflow.Id, "ref:vault:app/new1#value"),
            ("secrets.bind", workflow.Id, "ref:vault:app/new2#value"));
    }

    [Fact]
    public async Task An_import_that_bound_references_audits_each_binding_against_the_new_workflow_after_it_committed()
    {
        var workflowId = Guid.NewGuid();
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflowId, null), Guid.NewGuid(), 1, VersionPublished: true)
            {
                BoundReferences = ["ref:vault:app/a#value", "ref:vault:app/b#value"],
            });

        await sut.ImportWorkflowAsync(userId, ImportRequest());

        AuditedActions().Should().Equal("workflow.imported", "secrets.bind", "secrets.bind");
        SecretRows().Should().Equal(
            ("secrets.bind", workflowId, "ref:vault:app/a#value"),
            ("secrets.bind", workflowId, "ref:vault:app/b#value"));
    }

    [Fact]
    public async Task An_import_the_library_refuses_audits_nothing()
    {
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new Editor.InvalidWorkflowEditRequestException("A secret reference was refused.", "secret-refused"));

        var act = () => sut.ImportWorkflowAsync(userId, ImportRequest());

        await act.Should().ThrowAsync<WorkflowSaveRefusedException>();
        AuditedActions().Should().BeEmpty();
    }

    [Fact]
    public async Task A_rollback_that_rebound_references_audits_each_swap_against_the_workflow_after_it_committed()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.RollbackAsync(userId, workflow.Id, 1, Arg.Any<CancellationToken>())
            .Returns(new Editor.WorkflowEditResult(Response(workflow.Id, RoomInput), Guid.NewGuid(), 3, VersionPublished: true)
            {
                BoundReferences = ["ref:vault:app/old#value"],
                DroppedReferences = ["ref:vault:app/new#value"],
            });

        await sut.RollbackWorkflowAsync(userId, workflow.Id, 1);

        AuditedActions().Should().Equal("workflow.version.rolledback", "secrets.unbind", "secrets.bind");
        SecretRows().Should().Equal(
            ("secrets.unbind", workflow.Id, "ref:vault:app/new#value"),
            ("secrets.bind", workflow.Id, "ref:vault:app/old#value"));
    }

    [Fact]
    public async Task A_rollback_the_library_refuses_audits_nothing()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.RollbackAsync(userId, workflow.Id, 1, Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new Editor.InvalidWorkflowEditRequestException("A secret reference was refused.", "secret-refused"));

        var act = () => sut.RollbackWorkflowAsync(userId, workflow.Id, 1);

        await act.Should().ThrowAsync<WorkflowSaveRefusedException>();
        AuditedActions().Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_refused_with_a_code_keeps_the_code()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new Editor.InvalidWorkflowEditRequestException("The value was not sent back.", "secret-value-unmatched"));

        var coded = (await ((Func<Task>)(() => sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true))))
            .Should().ThrowAsync<WorkflowSaveRefusedException>()).Which;

        coded.Code.Should().Be("secret-value-unmatched");
        coded.Message.Should().Be("The value was not sent back.");
    }

    [Fact]
    public async Task A_save_the_library_refuses_audits_no_binding()
    {
        var workflow = await SeedPublishedAsync(RoomInput);
        editor.UpdateAsync(userId, workflow.Id, Arg.Any<Editor.UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new Editor.InvalidWorkflowEditRequestException("A secret reference was refused."));

        var act = () => sut.UpdateWorkflowAsync(userId, workflow.Id, UpdateRequest(autoPublish: true));

        await act.Should().ThrowAsync<WorkflowValidationException>();
        AuditedActions().Should().BeEmpty();
    }

    private static Editor.WorkflowEditResult Unpublished(WorkflowResponse workflow) =>
        new(workflow, Guid.NewGuid(), 1, VersionPublished: false);

    private WorkflowResponse Response(Guid workflowId, string? inputs) => new(
        workflowId, "Saved", null, null, "{\"nodes\":[],\"edges\":[]}", inputs, null, false, null, null, null,
        userId, now, now, null, null);

    private static CreateWorkflowRequest CreateRequest() =>
        new("Saved", null, "{\"nodes\":[],\"edges\":[]}", null, null);

    private static UpdateWorkflowRequest UpdateRequest(bool autoPublish) =>
        new("Saved", null, "{\"nodes\":[],\"edges\":[]}", null, null, AutoPublish: autoPublish);

    private static WorkflowImportRequest ImportRequest() => new(
        new WorkflowExportDto("1.0", DateTimeOffset.UnixEpoch, "Imported", null, "{\"nodes\":[],\"edges\":[]}", null, null, null, null),
        null, null, null, null);

    private List<(string Action, Guid EntityId, string Reference)> SecretRows() =>
        [.. audit.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(call => (Reeve.Application.Auditing.AuditEntry)call.GetArguments()[0]!)
            .Where(entry => entry.Action.StartsWith("secrets.", StringComparison.Ordinal))
            .Select(entry => (entry.Action, entry.EntityId!.Value,
                System.Text.Json.JsonSerializer.SerializeToElement(entry.Metadata).GetProperty("reference").GetString()!))];

    private List<string> AuditedActions() =>
        [.. audit.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(call => ((Reeve.Application.Auditing.AuditEntry)call.GetArguments()[0]!).Action)];

    private async Task SeedUserAsync()
    {
        if (!await db.Users.AnyAsync(u => u.Id == userId))
        {
            db.Users.Add(new User(userId, $"user_{userId:N}", "Test", null, UserStatus.Active, false));
            await db.SaveChangesAsync();
        }
    }

    private async Task<Workflow> SeedPublishedAsync(string inputs)
    {
        await SeedUserAsync();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Saved", null, "{}", inputs, null, true, userId, now);
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, "{}", inputs, null, userId, now,
            isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        workflow.SetCurrentVersion(version, now);
        db.WorkflowStore().WorkflowVersions.Add(version);
        await db.SaveBothAsync();
        return workflow;
    }

    private async Task<Workflow> SeedDraftOnlyAsync(string publishedInputs, string draftInputs)
    {
        await SeedUserAsync();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Saved", null, "{}", publishedInputs, null, true, userId, now);
        var draft = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, "{}", draftInputs, null, userId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        workflow.SetDraftVersion(draft, now);
        db.WorkflowStore().WorkflowVersions.Add(draft);
        await db.SaveBothAsync();
        return workflow;
    }

    private async Task<Automation> SeedAutomationAsync(Guid workflowId, string inputs)
    {
        var automation = new Automation(Guid.NewGuid(), "Porch", null, workflowId, inputs, true, false, userId, now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return automation;
    }

    private Task<bool> EnabledAsync(Guid automationId) =>
        db.Automations.AsNoTracking().Where(a => a.Id == automationId).Select(a => a.IsEnabled).SingleAsync();
}

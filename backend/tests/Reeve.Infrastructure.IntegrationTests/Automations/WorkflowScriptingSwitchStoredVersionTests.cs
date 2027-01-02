using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowScriptingSwitchStoredVersionTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly IDeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CSharpScripting);

    private static readonly string ScriptDefinition = JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "script", blockTypeId = "CSharpScript", position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } },
        },
        edges = Array.Empty<object>(),
    });

    private static readonly string NestedLowerCaseScriptDefinition = JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new
            {
                id = "try", blockTypeId = "TryCatch", position = new { x = 100, y = 0 }, configuration = new { },
                subCanvases = new Dictionary<string, object>
                {
                    ["Try"] = new
                    {
                        nodes = new object[] { new { id = "script", blockTypeId = "csharpscript", position = new { x = 0, y = 0 }, configuration = new { Code = "return 1;" } } },
                        edges = Array.Empty<object>(),
                    },
                },
            },
        },
        edges = Array.Empty<object>(),
    });

    private static readonly string EscapedScriptDefinition = ScriptDefinition.Replace("\"CSharpScript\"", "\"\\u0043SharpScript\"", StringComparison.Ordinal);

    private static readonly string NamesTheBlockInTextDefinition = JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "note", blockTypeId = "SendNotification", position = new { x = 100, y = 0 }, configuration = new { Title = "CSharpScript", Message = "" } },
        },
        edges = Array.Empty<object>(),
    });

    private static string CallsDefinition(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", position = new { x = 100, y = 0 }, configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = Array.Empty<object>(),
    });

    [Fact]
    public async Task A_publish_of_a_stored_draft_that_holds_a_script_node_is_refused()
    {
        await using var db = TestDbContextFactory.Create($"publish-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = new Workflow(Guid.NewGuid(), "Draft", null, userId, Now, null, null, null);
        var draft = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, ScriptDefinition, null, null, userId, Now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.WorkflowStore().SaveChangesAsync();
        workflow.SetDraftVersion(draft, Now);
        db.WorkflowStore().WorkflowVersions.Add(draft);
        await db.WorkflowStore().SaveChangesAsync();

        var publish = () => ServiceOver(db).PublishWorkflowAsync(userId, workflow.Id);

        (await publish.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
    }

    [Fact]
    public async Task A_publish_of_someone_elses_draft_is_not_answered_with_the_switch()
    {
        await using var db = TestDbContextFactory.Create($"publish-other-{Guid.NewGuid():N}");
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        db.SeedUser(owner);
        db.SeedUser(stranger);
        var workflow = new Workflow(Guid.NewGuid(), "Draft", null, owner, Now, null, null, null);
        var draft = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, ScriptDefinition, null, null, owner, Now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.WorkflowStore().SaveChangesAsync();
        workflow.SetDraftVersion(draft, Now);
        db.WorkflowStore().WorkflowVersions.Add(draft);
        await db.WorkflowStore().SaveChangesAsync();

        var publish = () => ServiceOver(db).PublishWorkflowAsync(stranger, workflow.Id);

        await publish.Should().ThrowAsync<WorkflowNotFoundException>();
    }

    [Fact]
    public async Task A_rollback_to_a_version_that_holds_a_script_node_is_refused()
    {
        await using var db = TestDbContextFactory.Create($"rollback-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = new Workflow(Guid.NewGuid(), "Old", null, userId, Now, null, null, null);
        var old = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, ScriptDefinition, null, null, userId, Now, isPublished: true, publishedAtUtc: Now);
        db.WorkflowStore().Workflows.Add(workflow);
        db.WorkflowStore().WorkflowVersions.Add(old);
        await db.WorkflowStore().SaveChangesAsync();

        var rollback = () => ServiceOver(db).RollbackWorkflowAsync(userId, workflow.Id, 1);

        (await rollback.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
    }

    [Fact]
    public async Task The_script_holders_are_the_callers_workflows_whose_current_version_or_draft_holds_a_script_node()
    {
        await using var db = TestDbContextFactory.Create($"holders-{Guid.NewGuid():N}");
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        db.SeedUser(owner);
        db.SeedUser(stranger);
        var published = await SeedAsync(db, owner, "Published script", ScriptDefinition);
        var nested = await SeedAsync(db, owner, "Nested script", NestedLowerCaseScriptDefinition);
        var drafted = await SeedAsync(db, owner, "Drafted script", SeededWorkflow.StartOnly);
        await AddDraftAsync(db, owner, drafted.WorkflowId, ScriptDefinition);
        await SeedAsync(db, owner, "Names the block in a message", NamesTheBlockInTextDefinition);
        await SeedAsync(db, owner, "Plain", SeededWorkflow.StartOnly);
        var removed = await SeedAsync(db, owner, "Script removed in a newer version", ScriptDefinition);
        await AddCurrentAsync(db, owner, removed.WorkflowId, SeededWorkflow.StartOnly);
        await SeedAsync(db, stranger, "Stranger's script", ScriptDefinition);
        var escaped = await SeedAsync(db, owner, "Escaped script", EscapedScriptDefinition);
        var both = await SeedAsync(db, owner, "Script in both", ScriptDefinition);
        await AddDraftAsync(db, owner, both.WorkflowId, NestedLowerCaseScriptDefinition);

        var holders = await ServiceOver(db).GetScriptHoldersAsync(owner);

        holders.PublishedHolderIds.Should().BeEquivalentTo([published.WorkflowId, nested.WorkflowId, escaped.WorkflowId, both.WorkflowId]);
        holders.DraftHolderIds.Should().BeEquivalentTo([drafted.WorkflowId, both.WorkflowId]);
    }

    [Fact]
    public async Task A_start_of_a_version_that_holds_a_script_node_is_held_and_raises_one_alert_for_the_workflow()
    {
        await using var db = TestDbContextFactory.Create($"gate-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scripted = await SeedAsync(db, userId, "Scripted", ScriptDefinition);
        var alerts = Substitute.For<IAlertRegistry>();
        var gate = GateOver(db, alerts);

        (await gate.JudgeAsync(scripted.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.SwitchedOff);
        (await gate.JudgeAsync(scripted.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.SwitchedOff);

        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Kind == WorkflowScriptingStartGate.AlertKind
                && r.Fingerprint.Parameters["workflowId"] == scripted.WorkflowId.ToString("D")
                && r.Payload.Message.StartsWith("Workflow 'Scripted' was not started")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        await alerts.Received(1).ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_start_of_a_workflow_that_calls_one_holding_a_script_node_is_held()
    {
        await using var db = TestDbContextFactory.Create($"gate-sub-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var child = await SeedAsync(db, userId, "Child", ScriptDefinition);
        var parent = await SeedAsync(db, userId, "Parent", CallsDefinition(child.WorkflowId));

        (await GateOver(db, Substitute.For<IAlertRegistry>()).JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.SwitchedOff);
    }

    [Fact]
    public async Task A_callee_republished_without_the_script_block_lets_the_parent_start_again_without_a_restart()
    {
        await using var db = TestDbContextFactory.Create($"gate-republish-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var child = await SeedAsync(db, userId, "Child", ScriptDefinition);
        var parent = await SeedAsync(db, userId, "Parent", CallsDefinition(child.WorkflowId));
        var gate = GateOver(db, Substitute.For<IAlertRegistry>());
        (await gate.JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.SwitchedOff);

        var republished = new WorkflowVersion(Guid.NewGuid(), child.WorkflowId, 2, SeededWorkflow.StartOnly, null, null, userId, Now, isPublished: true, publishedAtUtc: Now);
        var store = db.WorkflowStore();
        var childRow = await store.Workflows.SingleAsync(w => w.Id == child.WorkflowId);
        store.WorkflowVersions.Add(republished);
        childRow.SetCurrentVersion(republished, Now);
        await store.SaveChangesAsync();

        (await gate.JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);
    }

    [Fact]
    public async Task A_start_of_a_workflow_that_calls_a_deleted_workflow_is_not_held_as_scripting()
    {
        await using var db = TestDbContextFactory.Create($"gate-deleted-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var parent = await SeedAsync(db, userId, "Parent", CallsDefinition(Guid.NewGuid()));

        (await GateOver(db, Substitute.For<IAlertRegistry>()).JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);
    }

    [Fact]
    public async Task A_start_of_two_workflows_that_call_each_other_without_a_script_node_ends_and_is_not_held()
    {
        await using var db = TestDbContextFactory.Create($"gate-cycle-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = await SeedWithIdAsync(db, userId, firstId, "First", CallsDefinition(secondId));
        await SeedWithIdAsync(db, userId, secondId, "Second", CallsDefinition(firstId));

        (await GateOver(db, Substitute.For<IAlertRegistry>()).JudgeAsync(first.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);
    }

    [Fact]
    public async Task A_start_of_a_version_without_a_script_node_anywhere_is_not_held_and_raises_nothing()
    {
        await using var db = TestDbContextFactory.Create($"gate-plain-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var child = await SeedAsync(db, userId, "Child", SeededWorkflow.StartOnly);
        var parent = await SeedAsync(db, userId, "Parent", CallsDefinition(child.WorkflowId));
        var alerts = Substitute.For<IAlertRegistry>();

        (await GateOver(db, alerts).JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task With_scripting_on_a_start_of_a_version_that_holds_a_script_node_no_plugin_provides_is_held_as_plugin_missing_and_raises_no_event()
    {
        await using var db = TestDbContextFactory.Create($"gate-missing-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scripted = await SeedAsync(db, userId, "Scripted", ScriptDefinition);
        var child = await SeedAsync(db, userId, "Child", NestedLowerCaseScriptDefinition);
        var parent = await SeedAsync(db, userId, "Parent", CallsDefinition(child.WorkflowId));
        var plain = await SeedAsync(db, userId, "Plain", SeededWorkflow.StartOnly);
        var alerts = Substitute.For<IAlertRegistry>();
        var gate = GateOver(db, alerts, DeploymentCapabilities.All);

        (await gate.JudgeAsync(scripted.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.PluginMissing);
        (await gate.JudgeAsync(parent.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.PluginMissing);
        (await gate.JudgeAsync(plain.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task With_scripting_on_a_start_of_a_version_that_holds_a_script_node_runs_once_the_plugin_provides_the_block()
    {
        await using var db = TestDbContextFactory.Create($"gate-provided-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scripted = await SeedAsync(db, userId, "Scripted", ScriptDefinition);
        var blocks = new WorkflowBlockRegistry([], [], true);
        var gate = GateOver(db, Substitute.For<IAlertRegistry>(), DeploymentCapabilities.All, blocks);
        (await gate.JudgeAsync(scripted.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.PluginMissing);

        blocks.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptPluginBlockFactory()]);

        (await gate.JudgeAsync(scripted.VersionId, CancellationToken.None)).Should().Be(ScriptBlockStart.Runs);
    }

    [Fact]
    public async Task With_scripting_off_a_start_is_held_as_switched_off_even_when_the_plugin_block_is_registered()
    {
        await using var db = TestDbContextFactory.Create($"gate-off-provided-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scripted = await SeedAsync(db, userId, "Scripted", ScriptDefinition);
        var blocks = new WorkflowBlockRegistry([], [], true);
        blocks.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptPluginBlockFactory()]);

        (await GateOver(db, Substitute.For<IAlertRegistry>(), Off, blocks).JudgeAsync(scripted.VersionId, CancellationToken.None))
            .Should().Be(ScriptBlockStart.SwitchedOff);
    }

    private static Task<(Guid WorkflowId, Guid VersionId)> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition) =>
        SeedWithIdAsync(db, userId, Guid.NewGuid(), name, definition);

    private static async Task<(Guid WorkflowId, Guid VersionId)> SeedWithIdAsync(ReeveDbContext db, Guid userId, Guid workflowId, string name, string definition)
    {
        var workflow = SeededWorkflow.New(workflowId, name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var versionId = await db.WorkflowStore().WorkflowVersions.Where(v => v.WorkflowId == workflow.Id).Select(v => v.Id).SingleAsync();
        return (workflow.Id, versionId);
    }

    private static async Task AddDraftAsync(ReeveDbContext db, Guid userId, Guid workflowId, string definition)
    {
        var store = db.WorkflowStore();
        var row = await store.Workflows.SingleAsync(w => w.Id == workflowId);
        var draft = new WorkflowVersion(Guid.NewGuid(), workflowId, 2, definition, null, null, userId, Now);
        store.WorkflowVersions.Add(draft);
        row.SetDraftVersion(draft, Now);
        await store.SaveChangesAsync();
    }

    private static async Task AddCurrentAsync(ReeveDbContext db, Guid userId, Guid workflowId, string definition)
    {
        var store = db.WorkflowStore();
        var row = await store.Workflows.SingleAsync(w => w.Id == workflowId);
        var current = new WorkflowVersion(Guid.NewGuid(), workflowId, 2, definition, null, null, userId, Now, isPublished: true, publishedAtUtc: Now);
        store.WorkflowVersions.Add(current);
        row.SetCurrentVersion(current, Now);
        await store.SaveChangesAsync();
    }

    private static WorkflowScriptingStartGate GateOver(
        ReeveDbContext db, IAlertRegistry alerts, IDeploymentCapabilities? capabilities = null, WorkflowBlockRegistry? blocks = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkflowStore>(new EfWorkflowStore(db.WorkflowStore()));
        services.AddSingleton(alerts);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new WorkflowScriptingStartGate(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), capabilities ?? Off,
            blocks ?? new WorkflowBlockRegistry([], [], true), clock, NullLogger<WorkflowScriptingStartGate>.Instance);
    }

    private static WorkflowService ServiceOver(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var blocks = new WorkflowBlockRegistry([], [], true);
        return new WorkflowService(
            db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks, clock), WorkflowContextForTests.CatalogOver(db, blocks),
            clock, blocks, Substitute.For<IAuditWriter>(), Substitute.For<IDeviceModelRevalidator>(),
            Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new WorkflowDefinitionSecrets(blocks, null), Off, WorkflowContextForTests.CompanionsFor(db));
    }
}

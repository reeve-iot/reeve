using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Compilation;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowServiceImportValidationTests : IDisposable
{
    private readonly ReeveDbContext _db;
    private readonly WorkflowService _sut;

    public WorkflowServiceImportValidationTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ReeveDbContext(options);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var blocks = new WorkflowBlockRegistry([], [], true);
        _sut = new WorkflowService(_db, _db.WorkflowStore(), WorkflowContextForTests.EditorFor(_db, blocks), WorkflowContextForTests.CatalogOver(_db, blocks), clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("42")]
    [InlineData("\"hello\"")]
    [InlineData("null")]
    [InlineData("true")]
    public async Task ValidateWorkflowImportAsync_rejects_valid_json_that_is_not_an_object(string definitionJson)
    {
        var act = async () => await _sut.ValidateWorkflowImportAsync(definitionJson, null, null);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>().WithMessage("*cannot be read*");
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_rejects_malformed_json()
    {
        var act = async () => await _sut.ValidateWorkflowImportAsync("{ not json", null, null);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>().WithMessage("*cannot be read*");
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_malformed_json_does_not_leak_parser_internals()
    {
        var act = async () => await _sut.ValidateWorkflowImportAsync("{ this is : not json", null, null);

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().NotContain("BytePositionInLine")
            .And.NotContain("LineNumber")
            .And.NotContain("invalid start of")
            .And.Contain("not one JSON value");
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_refuses_an_object_with_no_nodes_as_unreadable()
    {
        var act = async () => await _sut.ValidateWorkflowImportAsync("{}", null, null);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>().WithMessage("*no 'nodes'*");
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_scans_nodes_and_reports_unknown_block_types()
    {
        const string definition = """
        {
          "nodes": [
            { "id": "input", "blockTypeId": "WorkflowInput" },
            { "id": "n1", "blockTypeId": "NoSuchBlock" }
          ],
          "edges": [
            { "id": "e1", "sourceNodeId": "input", "targetNodeId": "n1", "mappings": {} }
          ]
        }
        """;

        var result = await _sut.ValidateWorkflowImportAsync(SeededWorkflow.WellFormed(definition), null, null);

        result.MissingBlockTypeIds.Should().Contain("NoSuchBlock");
    }

    [Fact]
    public async Task DiffVersionsAsync_refuses_a_version_whose_definition_is_not_a_canvas()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _db.Users.Add(new User(userId, $"user_{userId:N}", "Test", null, UserStatus.Active, false));
        var wf = SeededWorkflow.New(Guid.NewGuid(), "Garbage WF", null, "{}", null, null, true, userId, now, null);
        _db.WorkflowStore().Workflows.Add(wf);
        await _db.SaveBothAsync();

        var v1 = new WorkflowVersion(Guid.NewGuid(), wf.Id, 1, "42", null, null, userId, now, isPublished: true, publishedAtUtc: now);
        var v2 = new WorkflowVersion(Guid.NewGuid(), wf.Id, 2, "{ not json", null, null, userId, now, isPublished: true, publishedAtUtc: now);
        _db.WorkflowStore().WorkflowVersions.AddRange(v1, v2);
        await _db.SaveBothAsync();

        var diff = async () => await _sut.DiffVersionsAsync(userId, wf.Id, 1, 2);

        (await diff.Should().ThrowAsync<InvalidWorkflowDefinitionException>())
            .Which.Message.Should().Contain("version 1");
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_duplicate_node_ids()
    {
        const string definition = """
        { "nodes": [
            { "id": "dup", "blockTypeId": "GetDevices" },
            { "id": "dup", "blockTypeId": "SendNotification" }
        ], "edges": [] }
        """;
        var request = new CreateWorkflowRequest("Dup WF", null, SeededWorkflow.WellFormed(definition), null, null);

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(), request);

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("duplicate-node-id")
            .And.Contain("'dup'")
            .And.NotContain("An item with the same key");
        (await _db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_duplicate_node_ids_inside_a_sub_canvas()
    {
        const string definition = """
        { "nodes": [
            { "id": "loop", "blockTypeId": "ForLoop", "subCanvases": {
                "body": { "nodes": [
                    { "id": "inner", "blockTypeId": "GetDevices" },
                    { "id": "inner", "blockTypeId": "SendNotification" }
                ] } } }
        ] }
        """;
        var request = new CreateWorkflowRequest("Nested Dup WF", null, SeededWorkflow.WellFormed(definition), null, null);

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(), request);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
        (await _db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_subworkflow_with_dynamic_workflowid()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "sub", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = "${input.x}" } }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "sub", mappings = Array.Empty<object>() }
            }
        });

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(),
            new CreateWorkflowRequest("x", null, SeededWorkflow.WellFormed(json), null, null));

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("WorkflowId must be a fixed workflow id");
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_subworkflow_with_edge_into_workflowid()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "src", blockTypeId = "some-block" },
                new { id = "sub", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = Guid.NewGuid().ToString() } }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "src", mappings = Array.Empty<object>() },
                new { id = "c1", sourceNodeId = "src", targetNodeId = "sub",
                      mappings = new Dictionary<string, object> { ["WorkflowId"] = new { type = "direct", sourceOutputName = "out" } } }
            }
        });

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(),
            new Reeve.Contracts.CreateWorkflowRequest("x", null, SeededWorkflow.WellFormed(json), null, null));

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("wiring an edge into the WorkflowId input is not allowed");
    }

    [Fact]
    public async Task CreateWorkflowAsync_accepts_same_id_reused_across_separate_canvases()
    {
        const string definition = """
        { "nodes": [
            { "id": "shared", "blockTypeId": "GetDevices" },
            { "id": "loop", "blockTypeId": "ForLoop", "subCanvases": {
                "body": { "nodes": [ { "id": "shared", "blockTypeId": "SendNotification" } ] } } }
        ] }
        """;
        var request = new CreateWorkflowRequest("Cross-canvas WF", null, SeededWorkflow.WellFormed(definition), null, null);

        var result = (await _sut.CreateWorkflowAsync(Guid.NewGuid(), request)).Workflow;

        result.Should().NotBeNull();
        (await _db.WorkflowStore().Workflows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_duplicate_node_ids_with_pascal_case_keys()
    {
        const string definition = """
        { "Nodes": [
            { "Id": "dup", "blockTypeId": "GetDevices" },
            { "Id": "dup", "blockTypeId": "SendNotification" }
        ] }
        """;
        var request = new CreateWorkflowRequest("Pascal Dup WF", null, definition, null, null);

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(), request);

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("rule L5").And.Contain("'Nodes'").And.Contain("'nodes'");
        (await _db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreateWorkflowAsync_rejects_multiple_nodes_without_an_id()
    {
        const string definition = """
        { "nodes": [
            { "blockTypeId": "GetDevices" },
            { "blockTypeId": "SendNotification" }
        ] }
        """;
        var request = new CreateWorkflowRequest("No-id WF", null, definition, null, null);

        var act = async () => await _sut.CreateWorkflowAsync(Guid.NewGuid(), request);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
        (await _db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_rejects_a_second_root_node()
    {
        const string json = """
        {
          "nodes": [
            { "id": "__workflow_input__", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 } },
            { "id": "notify", "blockTypeId": "SendNotification", "position": { "x": 1, "y": 0 } },
            { "id": "a", "blockTypeId": "TestBlock", "position": { "x": 2, "y": 0 } }
          ],
          "edges": [
            { "id": "e1", "sourceNodeId": "__workflow_input__", "targetNodeId": "a", "mappings": {} },
            { "id": "e2", "sourceNodeId": "notify", "targetNodeId": "a", "mappings": {} }
          ]
        }
        """;

        var act = async () => await _sut.ValidateWorkflowImportAsync(SeededWorkflow.WellFormed(json), null, null);

        (await act.Should().ThrowAsync<WorkflowDoesNotCompileException>()).Which.Diagnostics
            .Should().Contain(d => d.RuleId == CompilationRules.ExtraRoot);
    }

    [Fact]
    public async Task ValidateWorkflowImportAsync_accepts_a_single_input_root_spine()
    {
        const string json = """
        {
          "nodes": [
            { "id": "__workflow_input__", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 } },
            { "id": "a", "blockTypeId": "TestBlock", "position": { "x": 1, "y": 0 } }
          ],
          "edges": [
            { "id": "e1", "sourceNodeId": "__workflow_input__", "targetNodeId": "a", "mappings": {} }
          ]
        }
        """;

        var act = async () => await _sut.ValidateWorkflowImportAsync(SeededWorkflow.WellFormed(json), null, null);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task PublishWorkflowAsync_rejects_draft_with_dynamic_subworkflow_workflowid()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var createResult = await CreateStoredAsync(userId, "Pin WF");

        var badDefinition = SeededWorkflow.WellFormed("""
        {
          "nodes": [
            { "id": "sub", "blockTypeId": "SubWorkflow", "configuration": { "WorkflowId": "${input.x}" } }
          ]
        }
        """);
        var wfId = createResult.Id;
        var workflow = await _db.WorkflowStore().Workflows
            .Include(w => w.CurrentVersion)
            .Include(w => w.DraftVersion)
            .FirstAsync(w => w.Id == wfId);

        var badDraft = new WorkflowVersion(
            Guid.NewGuid(), wfId, 99, badDefinition,
            null, null, userId, now, "bad draft", isPublished: false);
        _db.WorkflowStore().WorkflowVersions.Add(badDraft);
        workflow.SetDraftVersion(badDraft, now);
        await _db.SaveBothAsync();

        var act = async () => await _sut.PublishWorkflowAsync(userId, wfId);

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("WorkflowId must be a fixed workflow id");
    }

    [Fact]
    public async Task RollbackWorkflowAsync_rejects_target_with_dynamic_subworkflow_workflowid()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var createResult = await CreateStoredAsync(userId, "Rollback WF");
        var wfId = createResult.Id;

        var badDefinition = SeededWorkflow.WellFormed("""
        {
          "nodes": [
            { "id": "sub", "blockTypeId": "SubWorkflow", "configuration": { "WorkflowId": "${input.x}" } }
          ]
        }
        """);
        var badOldVersion = new WorkflowVersion(
            Guid.NewGuid(), wfId, 0, badDefinition,
            null, null, userId, now, "old bad version", isPublished: true, publishedAtUtc: now);
        _db.WorkflowStore().WorkflowVersions.Add(badOldVersion);
        await _db.SaveBothAsync();

        var act = async () => await _sut.RollbackWorkflowAsync(userId, wfId, 0);

        var ex = (await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>()).Which;
        ex.Message.Should().Contain("WorkflowId must be a fixed workflow id");
    }

    private const string StartOnly = """{"nodes":[{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    private async Task<WorkflowResponse> CreateStoredAsync(Guid userId, string name)
    {
        try
        {
            return (await _sut.CreateWorkflowAsync(userId, new CreateWorkflowRequest(name, null, StartOnly, null, null))).Workflow;
        }
        catch (WorkflowSaveNotPublishedException unfinished)
        {
            return unfinished.Answer.Workflow;
        }
    }
}

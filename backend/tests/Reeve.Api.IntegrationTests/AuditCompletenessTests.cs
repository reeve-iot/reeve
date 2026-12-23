using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AuditCompletenessTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AuditCompletenessTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private async Task<WorkflowResponse> CreateWorkflowAsync(string name = "Audit Test WF")
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.OneBlock, null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadCreatedWorkflowAsync())!;
    }

    private async Task<WorkflowResponse> UpdateWorkflowAsync(Guid workflowId, string newDefinition)
    {
        var request = new UpdateWorkflowRequest(
            "Audit Test WF", null, newDefinition, null, null, AutoPublish: true);
        var response = await client.PutAsJsonAsync($"api/workflows/{workflowId}", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await response.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!;
        updated.VersionPublished.Should().BeTrue("each update here publishes the version the rollback tests count");
        return updated.Workflow;
    }

    private const string DoesNotCompile = "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"NoSuchBlock\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}],\"edges\":[]}";

    private async Task<List<string>> AuditedActionsForAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().OrderBy(e => e.CreatedAtUtc).ToListAsync();
        return [.. entries
            .Where(e => e.MetadataJson is { } metadata && metadata.Contains(workflowId.ToString(), StringComparison.OrdinalIgnoreCase)
                || e.Description.Contains(workflowId.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(e => e.EventType)];
    }

    [Fact]
    [Trait("Category", "Audit")]
    public async Task Audit_Create_that_does_not_compile_records_the_workflow_and_no_version()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("draft-only create", null, SeededWorkflow.WellFormed(DoesNotCompile), null, null));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        created.VersionPublished.Should().BeFalse();
        created.Workflow.CurrentVersionId.Should().BeNull();
        created.Workflow.DraftVersionId.Should().NotBeNull();
        created.Diagnostics.Should().Contain(d => d.RuleId == "block-type-unknown" && d.NodeId == "n1");
        var actions = await AuditedActionsForAsync(created.Workflow.Id);
        actions.Should().Contain("workflow.created").And.NotContain("workflow.version.created",
            "no version was created as far as a run is concerned: nothing became current");
    }

    [Fact]
    [Trait("Category", "Audit")]
    public async Task Audit_Create_that_publishes_records_the_workflow_and_its_version()
    {
        await factory.SeedHouseholdMemberAsync();

        var workflow = await CreateWorkflowAsync("published create");

        workflow.CurrentVersionId.Should().NotBeNull();
        (await AuditedActionsForAsync(workflow.Id)).Should().Contain("workflow.created").And.Contain("workflow.version.created");
    }

    [Fact]
    [Trait("Category", "Audit")]
    public async Task Audit_Update_stored_as_a_draft_records_no_version()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("draft update");

        var response = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("draft update", null, DoesNotCompile, null, null, AutoPublish: true));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await response.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!;
        updated.VersionPublished.Should().BeFalse();
        updated.Workflow.CurrentVersionId.Should().Be(workflow.CurrentVersionId);
        updated.Diagnostics.Should().Contain(d => d.RuleId == "block-type-unknown");
        var actions = await AuditedActionsForAsync(workflow.Id);
        actions.Should().Contain("workflow.updated");
        actions.Count(a => a == "workflow.version.created").Should().Be(1, "only the create's version was published");
    }

    [Fact]
    [Trait("Category", "Audit")]
    [Trait("Category", "Rollback")]
    public async Task Audit_Rollback_writes_exactly_one_entry_with_correct_action_and_actor()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback Audit WF");
        await UpdateWorkflowAsync(workflow.Id, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}");

        var actorId = TestAuthHandler.UserId;

        var rollbackResponse = await client.PostAsync(
            $"api/workflows/{workflow.Id}/versions/1/rollback", null);

        rollbackResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "rollback to an existing version must succeed");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entries = await db.AuditEntries
            .AsNoTracking()
            .Where(e => e.EventType == "workflow.version.rolledback" && e.UserId == actorId)
            .ToListAsync();

        entries.Should().HaveCount(1,
            "performing one rollback must emit exactly one audit entry");

        var entry = entries[0];
        entry.UserId.Should().Be(actorId,
            "the audit entry must be attributed to the actor who performed the rollback");
        entry.MetadataJson.Should().NotBeNullOrEmpty(
            "the audit entry must carry rollback metadata");

        using var doc = JsonDocument.Parse(entry.MetadataJson!);
        var root = doc.RootElement;

        root.TryGetProperty("Id", out var workflowIdEl).Should().BeTrue(
            "metadata must contain the workflow Id");
        workflowIdEl.GetGuid().Should().Be(workflow.Id,
            "metadata workflow id must match the rolled-back workflow");

        root.TryGetProperty("To", out var toEl).Should().BeTrue(
            "metadata must contain the 'To' version number");
        toEl.GetInt32().Should().Be(1,
            "metadata 'To' must be the target version number (1)");

        root.TryGetProperty("NewVersion", out var newVersionEl).Should().BeTrue(
            "metadata must contain the 'NewVersion' number of the rollback copy");
        newVersionEl.GetInt32().Should().Be(3,
            "rollback after 2 existing versions must produce version 3");
    }

    [Fact]
    [Trait("Category", "Audit")]
    [Trait("Category", "Rollback")]
    public async Task Audit_Rollback_does_not_write_entry_when_rollback_to_active_version_rejected()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback Rejected WF");
        var actorId = TestAuthHandler.UserId;

        using var scopeBefore = factory.Services.CreateScope();
        var dbBefore = scopeBefore.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var countBefore = await dbBefore.AuditEntries
            .CountAsync(e => e.EventType == "workflow.version.rolledback" && e.UserId == actorId);

        var rollbackResponse = await client.PostAsync(
            $"api/workflows/{workflow.Id}/versions/1/rollback", null);

        rollbackResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "rolling back to the active version must be rejected with 400");

        using var scopeAfter = factory.Services.CreateScope();
        var dbAfter = scopeAfter.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var countAfter = await dbAfter.AuditEntries
            .CountAsync(e => e.EventType == "workflow.version.rolledback" && e.UserId == actorId);

        countAfter.Should().Be(countBefore,
            "a rejected rollback must not produce an audit entry");
    }

    [Fact]
    [Trait("Category", "Audit")]
    [Trait("Category", "Rollback")]
    public async Task Audit_Rollback_metadata_includes_correct_From_version()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("FromVersion WF");
        await UpdateWorkflowAsync(workflow.Id, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}");
        await UpdateWorkflowAsync(workflow.Id, "{\"nodes\":[{\"id\":\"n2\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n2\",\"targetNodeId\":\"math\",\"mappings\":{}}]}");

        var actorId = TestAuthHandler.UserId;

        var rollbackResponse = await client.PostAsync(
            $"api/workflows/{workflow.Id}/versions/1/rollback", null);
        rollbackResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entries3 = await db.AuditEntries
            .AsNoTracking()
            .Where(e => e.EventType == "workflow.version.rolledback" && e.UserId == actorId)
            .ToListAsync();
        entries3.Should().HaveCount(1, "exactly one rollback audit entry must exist");
        var entry = entries3[0];

        using var doc = JsonDocument.Parse(entry.MetadataJson!);
        var root = doc.RootElement;

        root.TryGetProperty("From", out var fromEl).Should().BeTrue(
            "metadata must contain the 'From' version number");
        fromEl.GetInt32().Should().Be(3,
            "the 'From' field must reflect the version that was active before the rollback");

        root.TryGetProperty("To", out var toEl).Should().BeTrue();
        toEl.GetInt32().Should().Be(1);

        root.TryGetProperty("NewVersion", out var newEl).Should().BeTrue();
        newEl.GetInt32().Should().Be(4,
            "after 3 existing versions, the rollback copy must be version 4");
    }
}

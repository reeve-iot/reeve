using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using CreateWorkflowRequest = Reeve.Contracts.CreateWorkflowRequest;
using Reeve.Domain.Permissions;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Editor;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowDraftAnalysisApiTests : IDisposable
{
    private const string ProjectionRule = "json-projection-invalid";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDraftAnalysisApiTests(ReeveApiFactory factory)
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

    private static string WireFromJsonOutput(object? projection) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "wait", blockTypeId = "WaitForTrigger", position = new { x = 100, y = 0 }, configuration = new { } },
            new { id = "math", blockTypeId = "Math", position = new { x = 200, y = 0 }, configuration = new { Op = "Add", B = 1 } },
        },
        edges = new object[]
        {
            new { id = "e1", sourceNodeId = "start", targetNodeId = "wait", mappings = new { } },
            new
            {
                id = "e2", sourceNodeId = "wait", targetNodeId = "math",
                mappings = new Dictionary<string, object?>
                {
                    ["A"] = projection is null
                        ? new { type = "direct", sourceOutputName = "TriggerData" }
                        : new { type = "direct", sourceOutputName = "TriggerData", projection },
                },
            },
        },
    });

    private static string ConditionExpression(string expression) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "gate", blockTypeId = "IfElse", position = new { x = 100, y = 0 }, configuration = new { Condition = expression } },
        },
        edges = new object[] { new { id = "e1", sourceNodeId = "start", targetNodeId = "gate", mappings = new { } } },
    });

    private async Task<DraftAnalysisResponse> AnalyzeAsync(string definitionJson, long revision)
    {
        var response = await client.PostAsJsonAsync(
            "api/workflows/analysis", new DraftAnalysisRequest(null, revision, definitionJson));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<DraftAnalysisResponse>())!;
    }

    [Fact]
    public async Task A_wire_from_a_Json_output_with_no_projection_is_graded_and_the_revision_is_echoed()
    {
        var answer = await AnalyzeAsync(WireFromJsonOutput(null), revision: 7);

        answer.Revision.Should().Be(7);
        answer.Diagnostics.Should().Contain(d => d.RuleId == ProjectionRule && d.NodeId == "math");
    }

    [Fact]
    public async Task A_bare_trigger_payload_key_in_a_Boolean_expression_is_refused_before_any_save_and_the_jsonPath_form_is_not()
    {
        var bare = await AnalyzeAsync(ConditionExpression("expr:${trigger.someField}"), revision: 1);
        var projected = await AnalyzeAsync(ConditionExpression("expr:jsonPath(${trigger.someField}, \"$.value\", \"Boolean\")"), revision: 2);

        bare.Diagnostics.Should().Contain(d => d.RuleId == "expression-type-mismatch" && d.NodeId == "gate");
        projected.Diagnostics.Should().NotContain(d => d.NodeId == "gate");
    }

    [Fact]
    public async Task A_projection_on_the_wire_clears_the_missing_projection_finding()
    {
        var answer = await AnalyzeAsync(WireFromJsonOutput(new { path = "$.n" }), revision: 8);

        answer.Diagnostics.Should().NotContain(d => d.RuleId == ProjectionRule && d.NodeId == "math");
    }

    [Fact]
    public async Task A_draft_that_names_another_users_workflow_is_not_found()
    {
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>().InitializeAsync();
        }

        var ownerId = await factory.CreateUserAsync($"analysis_owner_{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = ownerId;
        var created = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            Name: $"zzAnalysis_{Guid.NewGuid():N}", Description: null, DefinitionJson: SeededWorkflow.StartOnly,
            InputParametersJson: null, OutputParametersJson: null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;

        TestAuthHandler.UserId = defaultUserId;
        var response = await client.PostAsJsonAsync(
            "api/workflows/analysis", new DraftAnalysisRequest(workflowId, 1, SeededWorkflow.StartOnly));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "the workflow exists, and it is not the caller's");
    }

    [Fact]
    public async Task A_draft_holding_a_script_block_is_refused_without_workflows_scripting_and_the_refusal_is_not_audited()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);
        var script = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
                new { id = "script", blockTypeId = "CSharpScript", position = new { x = 100, y = 0 }, configuration = new { Code = "Output[\"x\"] = 1;" } },
            },
            edges = new object[] { new { id = "e", sourceNodeId = "start", targetNodeId = "script", mappings = new { } } },
        });

        for (var edit = 1; edit <= 3; edit++)
        {
            var response = await client.PostAsJsonAsync("api/workflows/analysis", new DraftAnalysisRequest(null, edit, script));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync()).Should().Contain("workflows.scripting");
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.AnyAsync(a => a.EventType == "workflow.scripting.denied")).Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_without_automations_manage_is_refused()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AutomationsManage);

        var response = await client.PostAsJsonAsync(
            "api/workflows/analysis", new DraftAnalysisRequest(null, 1, WireFromJsonOutput(null)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

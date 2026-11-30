using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Debug;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowDebuggerApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDebuggerApiTests(ReeveApiFactory factory)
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

    private static string BuildMathWorkflowDefinition()
    {
        var definition = new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new
                {
                    id = "math-1",
                    blockTypeId = "Math",
                    configuration = new { A = 1, B = 2, Op = "Add" },
                    position = new { x = 100, y = 100 },
                },
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "math-1", mappings = Array.Empty<object>() },
            },
        };
        return JsonSerializer.Serialize(definition);
    }

    private async Task<Guid> CreateWorkflowAsync(string name)
    {
        await factory.SeedHouseholdMemberAsync();
        var req = new CreateWorkflowRequest(
            name,
            null,
            SeededWorkflow.WellFormed(BuildMathWorkflowDefinition()),
            null,
            null);

        var resp = await client.PostAsJsonAsync("/api/workflows", req);
        resp.EnsureSuccessStatusCode();
        var wf = await resp.Content.ReadCreatedWorkflowAsync();
        wf!.CurrentVersionId.Should().NotBeNull("a debug session runs the published version, so the fixture must compile");
        return wf.Id;
    }

    private async Task<WorkflowDebugSessionResponse> CreateDebugSessionAsync(Guid workflowId)
    {
        var resp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        resp.StatusCode.Should().Be(HttpStatusCode.Created, "create debug session must return 201");
        var session = await resp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        session.Should().NotBeNull();
        return session!;
    }

    [Fact]
    public async Task CreateDebugSession_for_nonexistent_workflow_returns_not_found()
    {
        await factory.SeedHouseholdMemberAsync();

        var resp = await client.PostAsJsonAsync(
            $"/api/workflows/{Guid.NewGuid()}/debug-sessions",
            new CreateDebugSessionRequest());

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task create_session_returns_Idle_status()
    {
        var workflowId = await CreateWorkflowAsync("Debugger F1");

        var session = await CreateDebugSessionAsync(workflowId);

        session.Id.Should().NotBe(Guid.Empty);
        session.WorkflowId.Should().Be(workflowId);
        session.Status.Should().Be("Idle");
        session.CurrentPauseNodeId.Should().BeNull();
        session.WorkflowExecutionLogId.Should().BeNull();
    }

    [Fact]
    public async Task GET_session_returns_session_state()
    {
        var workflowId = await CreateWorkflowAsync("Debugger GET");
        var created = await CreateDebugSessionAsync(workflowId);

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{created.Id}");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        fetched.Should().NotBeNull();
        fetched!.Id.Should().Be(created.Id);
        fetched.Status.Should().Be("Idle");
    }

    [Fact]
    public async Task GET_snapshots_returns_empty_array_for_Idle_session()
    {
        var workflowId = await CreateWorkflowAsync("Debugger Snaps");
        var session = await CreateDebugSessionAsync(workflowId);

        var snapshotsResp = await client.GetAsync(
            $"/api/workflows/debug-sessions/{session.Id}/snapshots");
        snapshotsResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var snapshots = await snapshotsResp.Content.ReadFromJsonAsync<List<WorkflowDebugSnapshotResponse>>();
        snapshots.Should().NotBeNull();
        snapshots!.Should().BeEmpty();
    }

    [Fact]
    public async Task DELETE_session_removes_it()
    {
        var workflowId = await CreateWorkflowAsync("Debugger Delete");
        var session = await CreateDebugSessionAsync(workflowId);

        var deleteResp = await client.DeleteAsync($"/api/workflows/debug-sessions/{session.Id}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}");
        getResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task NonOwner_cannot_delete_another_users_session()
    {
        var workflowId = await CreateWorkflowAsync("Debugger Auth");

        var session = await CreateDebugSessionAsync(workflowId);

        var bobId = await factory.CreateUserAsync("bob-debugger-authz", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = bobId;
        TestAuthHandler.UserName = "bob-debugger-authz";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var deleteResp = await client.DeleteAsync($"/api/workflows/debug-sessions/{session.Id}");

        ((int)deleteResp.StatusCode).Should().BeOneOf(
            (int)HttpStatusCode.Unauthorized,
            (int)HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task execute_with_a_breakpoint_pauses_the_session_at_it()
    {
        var workflowId = await CreateWorkflowAsync("Debugger Breakpoint");
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest(BreakpointNodeIds: ["math-1"]));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = (await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>())!;

        var execResp = await client.PostAsync($"/api/workflows/debug-sessions/{session.Id}/execute", content: null);
        execResp.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        List<WorkflowDebugSnapshotResponse>? snapshots = null;
        WorkflowDebugSessionResponse? observed = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            snapshots = await (await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}/snapshots"))
                .Content.ReadFromJsonAsync<List<WorkflowDebugSnapshotResponse>>();
            observed = await (await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}"))
                .Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
            if (snapshots?.Count >= 1 && observed?.Status == "Paused")
                break;
        }

        snapshots.Should().NotBeNullOrEmpty("a bound hook captures the node the breakpoint names");
        observed!.Status.Should().Be("Paused", "the run stops at the breakpoint when the hook is bound");
    }

    [Fact]
    public async Task Execute_of_a_workflow_that_no_longer_compiles_answers_its_diagnostics_and_ends_the_session()
    {
        var blockTypeId = $"p6.gone.{Guid.NewGuid():N}";
        var registry = factory.Services.GetRequiredService<WorkflowBlockRegistry>();
        registry.ReplaceOwnedBlocks(blockTypeId, [new PortlessBlockFactory(blockTypeId)]);
        Guid workflowId;
        try
        {
            workflowId = await CreateWorkflowAsync("Debugger refused", DefinitionOver(blockTypeId));
        }
        finally
        {
            registry.RemoveOwnedBlocks(blockTypeId, [blockTypeId]);
        }
        var session = await CreateDebugSessionAsync(workflowId);

        var resp = await client.PostAsync($"/api/workflows/debug-sessions/{session.Id}/execute", null);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the run was refused before it started");
        var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("diagnostics").EnumerateArray()
            .Select(d => d.GetProperty("ruleId").GetString())
            .Should().Contain("block-type-unknown");
        (await GetSessionStatusAsync(session.Id)).Should().Be("Cancelled", "a session whose run was refused never idles");
        await using var scope = factory.Services.CreateAsyncScope();
        var refused = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .AsNoTracking().Where(row => row.WorkflowId == workflowId).ToListAsync();
        refused.Should().ContainSingle().Which.FailureReason.Should().Be(WorkflowFailureReasons.DidNotCompile);
    }

    [Fact]
    public async Task Execute_of_a_workflow_with_no_published_version_answers_400_and_ends_the_session()
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Debugger draft", null, SeededWorkflow.WellFormed(DefinitionOver("p6.never.registered")), null, null));
        created.EnsureSuccessStatusCode();
        var workflow = await created.Content.ReadCreatedDraftAsync();
        workflow.CurrentVersionId.Should().BeNull("a create that does not compile stays a draft");
        var session = await CreateDebugSessionAsync(workflow.Id);

        var resp = await client.PostAsync($"/api/workflows/debug-sessions/{session.Id}/execute", null);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetSessionStatusAsync(session.Id)).Should().Be("Cancelled");
    }

    private async Task<Guid> CreateWorkflowAsync(string name, string definition)
    {
        await factory.SeedHouseholdMemberAsync();
        var resp = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(name, null, SeededWorkflow.WellFormed(definition), null, null));
        resp.EnsureSuccessStatusCode();
        var wf = await resp.Content.ReadCreatedWorkflowAsync();
        wf.CurrentVersionId.Should().NotBeNull("the block is registered while the workflow is created");
        return wf.Id;
    }

    private async Task<string?> GetSessionStatusAsync(Guid sessionId)
    {
        var resp = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>())!.Status;
    }

    private static string DefinitionOver(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "n1", blockTypeId, configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c0", sourceNodeId = "in1", targetNodeId = "n1", mappings = Array.Empty<object>() },
        },
    });

    private sealed class PortlessBlockFactory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => new Nothing();

        private sealed class Nothing : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }
}

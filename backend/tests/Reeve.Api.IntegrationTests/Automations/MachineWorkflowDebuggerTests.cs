using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class MachineWorkflowDebuggerTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly ReeveApiFactory factory;
    private readonly WebApplicationFactory<Program> replica;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public MachineWorkflowDebuggerTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        replica = factory.WithWebHostBuilder(_ => { });
        client = replica.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        client.Dispose();
        replica.Dispose();
    }

    [Fact]
    public async Task A_debug_session_of_a_machine_run_is_driven_over_HTTP_and_the_hub()
    {
        var workflowId = await CreateWorkflowAsync();
        var created = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions", new CreateDebugSessionRequest(BreakpointNodeIds: ["n1"]));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var session = (await created.Content.ReadFromJsonAsync<WorkflowDebugSessionView>())!;
        session.Status.Should().Be("Idle");

        await using var connection = Hub();
        var notices = new ConcurrentDictionary<string, Channel<string>>();
        Channel<string> Of(string name) => notices.GetOrAdd(name, _ => Channel.CreateUnbounded<string>());
        Task<string> NextAsync(string name) => Of(name).Reader.ReadAsync().AsTask().WaitAsync(Generous);
        connection.On<string>("Paused", payload => Of("Paused").Writer.TryWrite(payload));
        connection.On<string>("Completed", status => Of("Completed").Writer.TryWrite(status));
        await connection.StartAsync();
        await connection.InvokeAsync("JoinDebugSession", session.Id.ToString());

        var executed = await client.PostAsJsonAsync($"/api/workflows/debug-sessions/{session.Id}/execute", new { });
        executed.StatusCode.Should().Be(HttpStatusCode.Accepted, await executed.Content.ReadAsStringAsync());

        (await NextAsync("Paused")).Should().Contain("\"nodeId\":\"n1\"");
        (await CommandAsync(connection, "Step", session.Id)).Should().Be("Applied");
        (await NextAsync("Paused")).Should().Contain("\"nodeId\":\"n2\"");
        (await CommandAsync(connection, "Resume", session.Id)).Should().Be("Applied");
        (await NextAsync("Completed")).Should().Be("Completed");

        var ended = await client.GetFromJsonAsync<WorkflowDebugSessionView>($"/api/workflows/debug-sessions/{session.Id}");
        ended!.Status.Should().Be("Completed");
        ended.WorkflowExecutionLogId.Should().Be(session.Id);
        var snapshots = await client.GetFromJsonAsync<List<WorkflowDebugSnapshotView>>(
            $"/api/workflows/debug-sessions/{session.Id}/snapshots");
        snapshots!.Select(snapshot => snapshot.NodeId).Should().Equal("n1", "n2");
        var again = await client.PostAsJsonAsync($"/api/workflows/debug-sessions/{session.Id}/execute", new { });
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await RefusesAnotherUserAsync(session.Id);
        await AllowsAnAdministratorAsync(session.Id);

        (await client.DeleteAsync($"/api/workflows/debug-sessions/{session.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task RefusesAnotherUserAsync(Guid sessionId)
    {
        TestAuthHandler.UserId = Guid.NewGuid();
        TestAuthHandler.UserName = "another-debug-user";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        (await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}/snapshots")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var stranger = Hub();
        await stranger.StartAsync();
        var join = () => stranger.InvokeAsync("JoinDebugSession", sessionId.ToString());
        await join.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>().WithMessage("*not the owner*");
        var step = () => stranger.InvokeAsync("Step", sessionId.ToString());
        await step.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>().WithMessage("*not the owner*");
        var breakpoints = () => stranger.InvokeAsync("SetBreakpoints", sessionId.ToString(), new List<string> { "n2" });
        await breakpoints.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>().WithMessage("*not the owner*");

        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task AllowsAnAdministratorAsync(Guid sessionId)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-debug-user", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserName = "admin-debug-user";

        (await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}/snapshots")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var administrator = Hub();
        await administrator.StartAsync();
        await administrator.InvokeAsync("JoinDebugSession", sessionId.ToString());

        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
    }

    private static async Task<string> CommandAsync(HubConnection connection, string command, Guid sessionId)
    {
        var answer = await connection.InvokeAsync<JsonElement>(command, sessionId.ToString());
        return answer.GetProperty("outcome").GetString()!;
    }

    private HubConnection Hub() => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/workflow-debug", options => options.UseTestServer(replica.Server))
        .Build();

    private async Task<Guid> CreateWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "n1", blockTypeId = "Math", configuration = new { A = 1, B = 1, Op = "Add" } },
                new { id = "n2", blockTypeId = "Math", configuration = new { A = 2, B = 1, Op = "Add" } },
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "n1", mappings = new { } },
                new { id = "c1", sourceNodeId = "n1", targetNodeId = "n2", mappings = new { } },
            },
        });
        var response = await client.PostAsJsonAsync(
            "/api/workflows", new CreateWorkflowRequest("machine debug", null, SeededWorkflow.WellFormed(definition), null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }
}

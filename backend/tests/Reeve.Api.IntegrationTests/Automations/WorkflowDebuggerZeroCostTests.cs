using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Debug;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowDebuggerZeroCostTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDebuggerZeroCostTests(ReeveApiFactory factory)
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

    private const string BenchmarkNodeBody = "// benchmark node";

    private static string Build50NodeWorkflowDefinition()
    {
        var nodes = new List<object>
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } }
        };
        var edges = new List<object>();
        var prev = "in1";
        for (var i = 1; i <= 50; i++)
        {
            var cur = $"n{i}";
            nodes.Add(new { id = cur, blockTypeId = "CSharpScript", configuration = new { Code = BenchmarkNodeBody } });
            edges.Add(new { id = $"c{i}", sourceNodeId = prev, targetNodeId = cur, mappings = Array.Empty<object>() });
            prev = cur;
        }

        return JsonSerializer.Serialize(new { nodes, edges });
    }

    private async Task<Guid> CreateBenchmarkWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantWorkflowsScriptingAsync();
        var req = new CreateWorkflowRequest(
            "Perf Benchmark WF",
            "50-node synthetic benchmark",
            SeededWorkflow.WellFormed(Build50NodeWorkflowDefinition()),
            null, null);
        var resp = await client.PostAsJsonAsync("/api/workflows", req);
        resp.EnsureSuccessStatusCode();
        var wf = await resp.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private async Task RunAsync(Guid workflowId, Guid? debugSessionId)
    {
        var engine = factory.Services.GetRequiredService<IWorkflowEngine>();
        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true, DebugSessionId = debugSessionId });
        await engine.ExecuteAsync(
            workflowId,
            fire: null,
            inputParameters: null);
    }

    private async Task<Guid> CreateIdleSessionAsync(Guid workflowId)
    {
        var sessions = factory.Services.GetRequiredService<IWorkflowDebugSessionService>();
        var session = await sessions.CreateAsync(workflowId, TestAuthHandler.UserId);
        return session.Id;
    }

    [Fact]
    public async Task A_bound_debug_session_with_no_breakpoints_does_no_work()
    {
        var workflowId = await CreateBenchmarkWorkflowAsync();
        var sessionId = await CreateIdleSessionAsync(workflowId);

        await RunAsync(workflowId, debugSessionId: sessionId);

        var sessions = factory.Services.GetRequiredService<IWorkflowDebugSessionService>();

        var session = await sessions.GetAsync(sessionId);
        session.Should().NotBeNull();
        session!.WorkflowExecutionLogId.Should().NotBeNull(
            "the engine binds the session to the execution log row before the per-node dispatch loop");
        var executionId = session.WorkflowExecutionLogId!.Value;

        var snapshots = await sessions.GetSnapshotsAsync(sessionId);
        snapshots.Should().BeEmpty(
            "a bound session with no breakpoints must not capture a snapshot for any node — a snapshot "
            + "here means the hook serialised inputs and variables on a run nobody is watching");

        sessions.GetHookForExecution(executionId).Should().BeNull(
            "the engine unregisters the hook when the execution completes");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logEntryCount = await db.WorkflowStore().WorkflowExecutionLogEntries
            .CountAsync(entry => entry.ExecutionLogId == executionId);
        logEntryCount.Should().BeGreaterThan(0,
            "debugMode:true still persists execution log entries; that cost is intended and is not the "
            + "debugger's");
    }
}

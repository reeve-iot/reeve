using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Debug;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowDebuggerCommandTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDebuggerCommandTests(ReeveApiFactory factory)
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


    private static string BuildTrivialWorkflowDefinition(int nodeCount = 3)
    {
        var nodes = new List<object>
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } }
        };
        var edges = new List<object>();
        var prev = "in1";
        for (var i = 0; i < nodeCount; i++)
        {
            var cur = $"n{i + 1}";
            nodes.Add(new { id = cur, blockTypeId = "GetRooms", configuration = new { } });
            edges.Add(new { id = $"c{i}", sourceNodeId = prev, targetNodeId = cur, mappings = Array.Empty<object>() });
            prev = cur;
        }

        return JsonSerializer.Serialize(new { nodes, edges });
    }

    private static string BuildSubWorkflowDefinition(Guid subWorkflowId)
    {
        var nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "n1", blockTypeId = "GetRooms", configuration = new { } },
            new
            {
                id = "n2",
                blockTypeId = "SubWorkflow",
                configuration = new { WorkflowId = subWorkflowId.ToString() }
            },
            new { id = "n3", blockTypeId = "GetRooms", configuration = new { } }
        };
        var edges = new object[]
        {
            new { id = "c0", sourceNodeId = "in1", targetNodeId = "n1", mappings = Array.Empty<object>() },
            new { id = "c1", sourceNodeId = "n1", targetNodeId = "n2", mappings = Array.Empty<object>() },
            new { id = "c2", sourceNodeId = "n2", targetNodeId = "n3", mappings = Array.Empty<object>() }
        };
        return JsonSerializer.Serialize(new { nodes, edges });
    }

    private static string BuildLongRunningSubWorkflowDefinition(Guid subWorkflowId)
    {
        var nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "n1", blockTypeId = "GetRooms", configuration = new { } },
            new
            {
                id = "n2",
                blockTypeId = "SubWorkflow",
                configuration = new { WorkflowId = subWorkflowId.ToString() }
            },
            new { id = "n3", blockTypeId = "GetRooms", configuration = new { } }
        };
        var edges = new object[]
        {
            new { id = "c0", sourceNodeId = "in1", targetNodeId = "n1", mappings = Array.Empty<object>() },
            new { id = "c1", sourceNodeId = "n1", targetNodeId = "n2", mappings = Array.Empty<object>() },
            new { id = "c2", sourceNodeId = "n2", targetNodeId = "n3", mappings = Array.Empty<object>() }
        };
        return JsonSerializer.Serialize(new { nodes, edges });
    }

    private async Task<Guid> CreateWorkflowWithDefinitionAsync(string definitionJson)
    {
        await factory.SeedHouseholdMemberAsync();
        var req = new CreateWorkflowRequest("Debug Cmd WF", null, SeededWorkflow.WellFormed(definitionJson), null, null);
        var resp = await client.PostAsJsonAsync("/api/workflows", req);
        resp.EnsureSuccessStatusCode();
        var wf = await resp.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private async Task<Guid> CreateWorkflowAsync(int nodeCount = 3)
    {
        return await CreateWorkflowWithDefinitionAsync(BuildTrivialWorkflowDefinition(nodeCount));
    }

    private async Task<Guid> LaunchAndWaitForPausedAsync(
        Guid workflowId,
        IReadOnlyList<string> breakpointNodeIds,
        int timeoutSeconds = 15)
    {
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest(BreakpointNodeIds: breakpointNodeIds));
        createResp.EnsureSuccessStatusCode();
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        await client.PostAsync($"/api/workflows/debug-sessions/{session!.Id}/execute", null);

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            var pollResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}");
            var s = await pollResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
            if (s?.Status == "Paused") break;
        }

        return session.Id;
    }

    private DebugCommands GetDebugService()
        => new(factory.Services.GetRequiredService<IWorkflowDebugSessions>());

    private sealed class DebugCommands(IWorkflowDebugSessions sessions)
    {
        public Task StepAsync(Guid sessionId) => SendAsync(sessionId, WorkflowDebugSessionCommand.Step, null);

        public Task StepIntoAsync(Guid sessionId) => SendAsync(sessionId, WorkflowDebugSessionCommand.Step, null);

        public Task StepOverAsync(Guid sessionId) => SendAsync(sessionId, WorkflowDebugSessionCommand.Step, null);

        public Task ResumeAsync(Guid sessionId, Guid actorUserId) =>
            SendAsync(sessionId, WorkflowDebugSessionCommand.Resume, actorUserId);

        public Task KillAsync(Guid sessionId, Guid actorUserId, string reason) =>
            SendAsync(sessionId, WorkflowDebugSessionCommand.Kill, actorUserId);

        private async Task SendAsync(Guid sessionId, WorkflowDebugSessionCommand command, Guid? actorUserId) =>
            (await sessions.CommandAsync(sessionId, command, actorUserId, CancellationToken.None))
                .Outcome.Should().Be(WorkflowDebugAnswerOutcome.Applied);
    }

    private async Task<WorkflowDebugSessionResponse?> PollUntilAsync(
        Guid sessionId,
        Func<WorkflowDebugSessionResponse, bool> isSettled,
        int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        WorkflowDebugSessionResponse? last = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            var pollResp = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}");
            if (!pollResp.IsSuccessStatusCode) break;
            last = await pollResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
            if (last is not null && isSettled(last)) break;
        }
        return last;
    }

    private async Task<WorkflowDebugSessionResponse?> PollUntilStatusAsync(
        Guid sessionId,
        string expectedStatus,
        int timeoutSeconds = 15)
        => await PollUntilAsync(sessionId, s => s.Status == expectedStatus, timeoutSeconds);

    [Fact]
    public async Task Session_status_is_Paused_on_first_breakpoint_hit()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var s = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}");
        var sessionState = await s.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        sessionState!.Status.Should().Be("Paused",
            "the session transitions " +
            "Idle→Bound→Running→Paused at the first breakpoint; Kill button is only enabled " +
            "when status is Paused or Running");
        sessionState.CurrentPauseNodeId.Should().Be("n1",
            "CurrentPauseNodeId must match the breakpoint node");
    }

    [Fact]
    public async Task Step_command_advances_from_n1_to_n2_and_captures_two_snapshots()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var beforeStepResp = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}");
        var beforeStep = await beforeStepResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        beforeStep!.CurrentPauseNodeId.Should().Be("n1",
            "session must be paused at n1 before sending Step");

        var debugService = GetDebugService();
        await debugService.StepAsync(sessionId);

        var afterStep = await PollUntilAsync(
            sessionId,
            s => s.Status == "Paused" && s.CurrentPauseNodeId == "n2",
            timeoutSeconds: 15);

        afterStep!.Status.Should().Be("Paused",
            "Step must cause the engine to pause at the next node (n2)");
        afterStep.CurrentPauseNodeId.Should().Be("n2",
            "Step from n1 must pause at n2");

        var snapshotsResp = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}/snapshots");
        var snapshots = await snapshotsResp.Content.ReadFromJsonAsync<List<WorkflowDebugSnapshotResponse>>();

        snapshots!.Count.Should().BeGreaterThanOrEqualTo(2,
            "Step must capture a snapshot at n1 (on first pause) and at n2 (after step)");

        var nodeIds = snapshots.Select(s => s.NodeId).ToList();
        nodeIds.Should().Contain("n1", "snapshot at n1 must exist (first breakpoint)");
        nodeIds.Should().Contain("n2", "snapshot at n2 must exist (after Step command)");
    }

    [Fact]
    public async Task StepInto_command_advances_the_session_past_current_node()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var debugService = GetDebugService();
        await debugService.StepIntoAsync(sessionId);

        var afterStepInto = await PollUntilAsync(
            sessionId,
            s => s.Status == "Completed" || (s.Status == "Paused" && s.CurrentPauseNodeId != "n1"),
            timeoutSeconds: 20);

        afterStepInto!.Status.Should().BeOneOf("Paused", "Completed",
            "StepInto must cause the engine to advance past the current paused node; " +
            "the session must not remain stuck at Paused on n1 indefinitely");
        afterStepInto.CurrentPauseNodeId.Should().NotBe("n1",
            "StepInto must move execution forward from n1");
    }

    [Fact]
    public async Task StepOver_command_advances_the_session_past_current_node()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var debugService = GetDebugService();
        await debugService.StepOverAsync(sessionId);

        var afterStepOver = await PollUntilAsync(
            sessionId,
            s => s.Status == "Completed" || (s.Status == "Paused" && s.CurrentPauseNodeId != "n1"),
            timeoutSeconds: 20);

        afterStepOver!.Status.Should().BeOneOf("Paused", "Completed",
            "StepOver must cause the engine to advance past the current paused node");
        afterStepOver.CurrentPauseNodeId.Should().NotBe("n1",
            "StepOver must move execution forward from n1");
    }

    [Fact]
    public async Task Resume_runs_workflow_to_Succeeded_execution_log_and_emits_resumed_audit_row()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var sessionBeforeResume = await (await client.GetAsync(
            $"/api/workflows/debug-sessions/{sessionId}")).Content
            .ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        var executionLogId = sessionBeforeResume!.WorkflowExecutionLogId;
        executionLogId.Should().NotBeNull("execution must be bound before Resume");

        using var preScope = factory.Services.CreateScope();
        var preDb = preScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditCountBefore = await preDb.AuditEntries
            .CountAsync(a => a.EventType == "workflow.debug.resumed");

        var debugService = GetDebugService();
        await debugService.ResumeAsync(sessionId, actorUserId: TestAuthHandler.UserId);

        var afterResume = await PollUntilAsync(sessionId, session => session.Status != "Paused", 10);
        afterResume!.Status.Should().BeOneOf(["Running", "Completed"],
            "Resume must take the session out of Paused; OnNodeAsync switches it to Running before " +
            "re-entering the engine dispatch loop, and the run ending takes it to Completed from there");

        var execLogSucceeded = false;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            using var execScope = factory.Services.CreateScope();
            var execDb = execScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var log = await execDb.WorkflowStore().WorkflowExecutionLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == executionLogId!.Value);
            if (log?.Status == WorkflowExecutionStatus.Succeeded)
            {
                execLogSucceeded = true;
                break;
            }
        }

        execLogSucceeded.Should().BeTrue(
            "After Resume with no further breakpoints the workflow must run to completion; " +
            "WorkflowExecutionLog.Status must reach Succeeded");

        var auditDeadline = DateTime.UtcNow.AddSeconds(5);
        int auditCountAfter = 0;
        while (DateTime.UtcNow < auditDeadline)
        {
            await Task.Delay(100);
            using var postScope = factory.Services.CreateScope();
            var postDb = postScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            auditCountAfter = await postDb.AuditEntries
                .CountAsync(a => a.EventType == "workflow.debug.resumed");
            if (auditCountAfter > auditCountBefore) break;
        }

        auditCountAfter.Should().BeGreaterThan(auditCountBefore,
            "ResumeAsync must emit a workflow.debug.resumed " +
            "audit entry");

        var ended = await PollUntilStatusAsync(sessionId, "Completed", timeoutSeconds: 15);
        ended!.Status.Should().Be("Completed",
            "the run finished, so the session watching it is over and the editor must be told");
    }

    [Fact]
    public async Task Kill_cancels_execution_log_and_emits_killed_audit_row()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1"]);

        var sessionState = await (await client.GetAsync(
            $"/api/workflows/debug-sessions/{sessionId}")).Content
            .ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        var execLogId = sessionState!.WorkflowExecutionLogId;
        execLogId.Should().NotBeNull("Kill requires a bound execution log");

        using var preScope = factory.Services.CreateScope();
        var preDb = preScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditCountBefore = await preDb.AuditEntries
            .CountAsync(a => a.EventType == "workflow.debug.killed");

        var debugService = GetDebugService();
        await debugService.KillAsync(sessionId, actorUserId: TestAuthHandler.UserId, reason: "test_kill");

        var execLogCancelled = false;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            using var execScope = factory.Services.CreateScope();
            var execDb = execScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var log = await execDb.WorkflowStore().WorkflowExecutionLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == execLogId!.Value);
            if (log?.Status == WorkflowExecutionStatus.Cancelled)
            {
                execLogCancelled = true;
                break;
            }
        }

        execLogCancelled.Should().BeTrue(
            "Kill must set WorkflowExecutionLog.Status to Cancelled; " +
            "OnNodeAsync throws OperationCanceledException which the engine catches and " +
            "writes WorkflowExecutionStatus.Cancelled to the log row");

        var auditDeadline = DateTime.UtcNow.AddSeconds(5);
        int auditCountAfter = 0;
        while (DateTime.UtcNow < auditDeadline)
        {
            await Task.Delay(100);
            using var postScope = factory.Services.CreateScope();
            var postDb = postScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            auditCountAfter = await postDb.AuditEntries
                .CountAsync(a => a.EventType == "workflow.debug.killed");
            if (auditCountAfter > auditCountBefore) break;
        }

        auditCountAfter.Should().BeGreaterThan(auditCountBefore,
            "KillAsync must emit a workflow.debug.killed " +
            "audit entry");

        var ended = await PollUntilStatusAsync(sessionId, "Cancelled", timeoutSeconds: 15);
        ended!.Status.Should().Be("Cancelled",
            "the run was cancelled, so the session watching it ends cancelled and the editor is told");
    }

    [Fact]
    public async Task Kill_stops_parent_before_sub_workflow_executes()
    {
        var subWorkflowDefinition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new
                {
                    id = "s1",
                    blockTypeId = "WaitForDuration",
                    configuration = new { DurationMs = 5000 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "s1", mappings = Array.Empty<object>() }
            }
        });
        var subWorkflowId = await CreateWorkflowWithDefinitionAsync(subWorkflowDefinition);

        var parentDefinition = BuildLongRunningSubWorkflowDefinition(subWorkflowId);
        var parentWorkflowId = await CreateWorkflowWithDefinitionAsync(parentDefinition);

        var sessionId = await LaunchAndWaitForPausedAsync(parentWorkflowId, ["n1"]);

        var sessionWhilePaused = await (await client.GetAsync(
            $"/api/workflows/debug-sessions/{sessionId}")).Content
            .ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        var parentExecLogId = sessionWhilePaused!.WorkflowExecutionLogId;
        parentExecLogId.Should().NotBeNull("Kill requires a bound execution log");

        var debugService = GetDebugService();
        var killStart = DateTime.UtcNow;
        await debugService.KillAsync(sessionId, actorUserId: TestAuthHandler.UserId, reason: "test_kill_before_sub");

        var execLogCancelled = false;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            using var execScope = factory.Services.CreateScope();
            var execDb = execScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var log = await execDb.WorkflowStore().WorkflowExecutionLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == parentExecLogId!.Value);
            if (log?.Status == WorkflowExecutionStatus.Cancelled)
            {
                execLogCancelled = true;
                break;
            }
        }

        var killElapsed = (DateTime.UtcNow - killStart).TotalSeconds;

        execLogCancelled.Should().BeTrue(
            "Kill must set parent WorkflowExecutionLog.Status to Cancelled; " +
            "the OperationCanceledException thrown by OnNodeAsync propagates to the engine's " +
            "catch block which writes WorkflowExecutionStatus.Cancelled");

        killElapsed.Should().BeLessThan(5.0,
            "Kill must complete well within the sub-workflow's 5-second WaitForDuration; " +
            "if the sub-workflow had started before Kill, the parent execution log would be blocked " +
            "for the full 5 s — reaching Cancelled in < 5 s proves Kill fired before the sub started");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var subLog = await db.WorkflowStore().WorkflowExecutionLogs
            .AsNoTracking()
            .Where(e => e.WorkflowId == subWorkflowId)
            .FirstOrDefaultAsync();

        subLog.Should().BeNull(
            "Kill at n1 breakpoint must prevent n2 (SubWorkflow) from dispatching; " +
            "no sub-workflow execution log row should exist because Kill stopped execution " +
            "before the SubWorkflow block was invoked");
    }

    [Fact]
    public async Task Restart_mode_supersession_cancels_execution_log_of_paused_debug_session()
    {
        await factory.SeedHouseholdMemberAsync();

        var definitionJson = SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new
                {
                    id = "pause1",
                    blockTypeId = "GetRooms",
                    configuration = new { }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "pause1", mappings = Array.Empty<object>() }
            }
        }));

        var wfReq = new CreateWorkflowRequest(
            "Restart Debug WF",
            null,
            SeededWorkflow.WellFormed(definitionJson),
            null,
            null,
            Mode: "Restart",
            MaxConcurrentRuns: 1,
            MaxQueuedRuns: 0,
            OverflowBehavior: "Drop");

        var wfResp = await client.PostAsJsonAsync("/api/workflows", wfReq);
        wfResp.EnsureSuccessStatusCode();
        var wf = await wfResp.Content.ReadCreatedWorkflowAsync();
        var workflowId = wf!.Id;

        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["pause1"]);

        var pausedResp = await client.GetAsync($"/api/workflows/debug-sessions/{sessionId}");
        var pausedState = await pausedResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        pausedState!.Status.Should().Be("Paused",
            "precondition: session must be Paused before triggering supersession");

        var firstExecLogId = pausedState.WorkflowExecutionLogId;
        firstExecLogId.Should().NotBeNull("execution log must be bound for the paused run");

        _ = Task.Run(() => client.PostAsync($"/api/workflows/{workflowId}/execute", null));

        var execLogCancelled = false;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var supersessionStart = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            using var execScope = factory.Services.CreateScope();
            var execDb = execScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var log = await execDb.WorkflowStore().WorkflowExecutionLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == firstExecLogId!.Value);
            if (log?.Status == WorkflowExecutionStatus.Cancelled)
            {
                execLogCancelled = true;
                break;
            }
        }

        execLogCancelled.Should().BeTrue(
            "Restart-mode supersession must cancel the in-flight run; " +
            "the coordinator fires leaseToken which propagates through the engine's CTS chain " +
            "and causes the WorkflowExecutionLog to reach Cancelled; " +
            "the frontend CancellationChainView reads this status to surface the supersession banner");

        var elapsedSeconds = (DateTime.UtcNow - supersessionStart).TotalSeconds;
        elapsedSeconds.Should().BeLessThan(10.0,
            "Restart supersession cancellation must propagate quickly; " +
            "the leaseToken fires immediately, WaitForCommandAsync picks it up, and the " +
            "OperationCanceledException propagates without blocking");
    }

    [Fact]
    public async Task Resume_stops_at_second_breakpoint_before_Completed()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);
        var sessionId = await LaunchAndWaitForPausedAsync(workflowId, ["n1", "n3"]);

        var debugService = GetDebugService();
        await debugService.ResumeAsync(sessionId, actorUserId: TestAuthHandler.UserId);

        var afterResume = await PollUntilAsync(
            sessionId,
            s => s.Status == "Paused" && s.CurrentPauseNodeId == "n3",
            timeoutSeconds: 15);

        afterResume!.Status.Should().Be("Paused",
            "Resume must stop at the next breakpoint (n3), not run past it");
        afterResume.CurrentPauseNodeId.Should().Be("n3",
            "Resume from n1 with a second breakpoint at n3 must pause at n3");
    }
}

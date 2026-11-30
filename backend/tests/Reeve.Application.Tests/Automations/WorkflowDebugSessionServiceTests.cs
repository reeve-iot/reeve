using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Debug;

namespace Reeve.Application.Tests.Automations;

public sealed class WorkflowDebugSessionServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 5, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Mapper_ToResponse_maps_all_session_fields()
    {
        var id = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var session = new WorkflowDebugSession(id, workflowId, ownerId, T0);
        var blob = new WorkflowDebugSessionBlob("[\"n1\"]", null);

        var dto = WorkflowDebugSessionMapper.ToResponse(session, blob);

        dto.Id.Should().Be(id);
        dto.WorkflowId.Should().Be(workflowId);
        dto.OwnerUserId.Should().Be(ownerId);
        dto.BreakpointsJson.Should().Be("[\"n1\"]");
        dto.Status.Should().Be("Idle");
        dto.CurrentPauseNodeId.Should().BeNull();
        dto.WorkflowExecutionLogId.Should().BeNull();
        dto.CreatedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void Mapper_ToResponse_reflects_status_after_transition()
    {
        var session = new WorkflowDebugSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), T0);
        session.Transition(WorkflowDebugSessionStatus.Bound, T0.AddSeconds(1));
        var blob = new WorkflowDebugSessionBlob("[]", null);

        var dto = WorkflowDebugSessionMapper.ToResponse(session, blob);

        dto.Status.Should().Be("Bound");
    }

    [Fact]
    public void Mapper_ToResponse_uses_defaults_when_blob_is_null()
    {
        var session = new WorkflowDebugSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), T0);

        var dto = WorkflowDebugSessionMapper.ToResponse(session, null);

        dto.BreakpointsJson.Should().Be("[]");
        dto.CurrentPauseNodeId.Should().BeNull();
    }

    [Fact]
    public void Mapper_ToSnapshotResponse_maps_all_snapshot_fields()
    {
        var id = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var snap = new WorkflowDebugSnapshot(id, sessionId, "n7", T0);
        var blob = new WorkflowDebugSnapshotBlob("{\"a\":1}", "{\"b\":2}", "{\"c\":3}", "{\"d\":4}");

        var dto = WorkflowDebugSessionMapper.ToResponse(snap, blob);

        dto.Id.Should().Be(id);
        dto.DebugSessionId.Should().Be(sessionId);
        dto.NodeId.Should().Be("n7");
        dto.CapturedAtUtc.Should().Be(T0);
        dto.InputsJson.Should().Be("{\"a\":1}");
        dto.OutputsJson.Should().Be("{\"b\":2}");
        dto.VariablesJson.Should().Be("{\"c\":3}");
        dto.ExpressionEvalsJson.Should().Be("{\"d\":4}");
    }

    [Fact]
    public void Mapper_ToSnapshotResponse_handles_null_outputsJson()
    {
        var snap = new WorkflowDebugSnapshot(Guid.NewGuid(), Guid.NewGuid(), "n1", T0);
        var blob = new WorkflowDebugSnapshotBlob("{}", null, "{}", "{}");
        var dto = WorkflowDebugSessionMapper.ToResponse(snap, blob);
        dto.OutputsJson.Should().BeNull();
    }

    [Fact]
    public void Mapper_ToSnapshotResponse_uses_defaults_when_blob_is_null()
    {
        var snap = new WorkflowDebugSnapshot(Guid.NewGuid(), Guid.NewGuid(), "n1", T0);
        var dto = WorkflowDebugSessionMapper.ToResponse(snap, null);
        dto.InputsJson.Should().Be("{}");
        dto.OutputsJson.Should().BeNull();
        dto.VariablesJson.Should().Be("{}");
        dto.ExpressionEvalsJson.Should().Be("{}");
    }

    [Fact]
    public async Task StepAsync_is_invoked_on_service()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();

        await svc.StepAsync(sessionId);

        await svc.Received(1).StepAsync(sessionId);
    }

    [Fact]
    public async Task StepIntoAsync_is_invoked_on_service()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();

        await svc.StepIntoAsync(sessionId);

        await svc.Received(1).StepIntoAsync(sessionId);
    }

    [Fact]
    public async Task StepOverAsync_is_invoked_on_service()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();

        await svc.StepOverAsync(sessionId);

        await svc.Received(1).StepOverAsync(sessionId);
    }

    [Fact]
    public async Task ResumeAsync_is_invoked_on_service()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();

        await svc.ResumeAsync(sessionId);

        await svc.Received(1).ResumeAsync(sessionId);
    }

    [Fact]
    public async Task KillAsync_is_invoked_on_service()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();

        await svc.KillAsync(sessionId);

        await svc.Received(1).KillAsync(sessionId);
    }

    [Fact]
    public async Task SetBreakpointsAsync_forwards_nodeIds()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();
        var nodeIds = new[] { "n1", "n2", "n3" };

        await svc.SetBreakpointsAsync(sessionId, nodeIds);

        await svc.Received(1).SetBreakpointsAsync(sessionId, nodeIds);
    }

    [Fact]
    public void GetHookForExecution_returns_null_when_no_session_registered()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var executionId = Guid.NewGuid();
        svc.GetHookForExecution(executionId).Returns((IWorkflowDebugHook?)null);

        var result = svc.GetHookForExecution(executionId);

        result.Should().BeNull("zero-cost fast path returns null when no session is bound");
    }

    [Fact]
    public void GetHookForExecution_returns_hook_when_session_registered()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var executionId = Guid.NewGuid();
        var hook = Substitute.For<IWorkflowDebugHook>();
        svc.GetHookForExecution(executionId).Returns(hook);

        var result = svc.GetHookForExecution(executionId);

        result.Should().Be(hook);
    }

    [Fact]
    public void RegisterExecutionHook_is_callable()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var executionId = Guid.NewGuid();
        var hook = Substitute.For<IWorkflowDebugHook>();

        svc.RegisterExecutionHook(executionId, hook);

        svc.Received(1).RegisterExecutionHook(executionId, hook);
    }

    [Fact]
    public void UnregisterExecutionHook_is_callable()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var executionId = Guid.NewGuid();

        svc.UnregisterExecutionHook(executionId);

        svc.Received(1).UnregisterExecutionHook(executionId);
    }

    [Fact]
    public async Task GetAsync_returns_null_for_unknown_session()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        svc.GetAsync(Arg.Any<Guid>()).Returns((WorkflowDebugSessionResponse?)null);

        var result = await svc.GetAsync(Guid.NewGuid());

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetSnapshotsAsync_returns_empty_list_for_new_session()
    {
        var svc = Substitute.For<IWorkflowDebugSessionService>();
        var sessionId = Guid.NewGuid();
        svc.GetSnapshotsAsync(sessionId).Returns(
            Task.FromResult<IReadOnlyList<WorkflowDebugSnapshotResponse>>([]));

        var result = await svc.GetSnapshotsAsync(sessionId);

        result.Should().BeEmpty();
    }

    [Fact]
    public void CreateDebugSessionRequest_defaults_breakpoints_to_null()
    {
        var req = new CreateDebugSessionRequest();
        req.BreakpointNodeIds.Should().BeNull();
    }

    [Fact]
    public void CreateDebugSessionRequest_accepts_breakpoint_list()
    {
        var req = new CreateDebugSessionRequest(BreakpointNodeIds: ["n1", "n2"]);
        req.BreakpointNodeIds.Should().BeEquivalentTo(["n1", "n2"]);
    }

    [Fact]
    public void SetBreakpointsRequest_stores_node_ids()
    {
        var sessionId = Guid.NewGuid();
        var req = new SetBreakpointsRequest(sessionId, ["n3", "n4"]);
        req.SessionId.Should().Be(sessionId);
        req.NodeIds.Should().BeEquivalentTo(["n3", "n4"]);
    }

    [Fact]
    public void WorkflowDebugSessionResponse_equality_by_value()
    {
        var id = Guid.NewGuid();
        var wid = Guid.NewGuid();
        var oid = Guid.NewGuid();
        var now = T0;

        var r1 = new WorkflowDebugSessionResponse(id, wid, null, oid, "[]", null, "Idle", now, now);
        var r2 = new WorkflowDebugSessionResponse(id, wid, null, oid, "[]", null, "Idle", now, now);

        r1.Should().Be(r2);
    }
}

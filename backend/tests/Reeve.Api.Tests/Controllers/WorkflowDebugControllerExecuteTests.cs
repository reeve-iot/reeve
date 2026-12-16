using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Automations;
using Reeve.Application.Abstractions;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Placement;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Debug;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkflowDebugControllerExecuteTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly IWorkflowDebugSessionService _sessions = Substitute.For<IWorkflowDebugSessionService>();
    private readonly IWorkflowDebugStarts _starts = Substitute.For<IWorkflowDebugStarts>();

    public WorkflowDebugControllerExecuteTests() =>
        _sessions.GetAsync(_sessionId, Arg.Any<CancellationToken>()).Returns(new WorkflowDebugSessionResponse(
            _sessionId, _workflowId, null, _userId, "[]", null, "Idle", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    [Theory]
    [InlineData(WorkflowAdmissionDecisionKind.Admitted)]
    [InlineData(WorkflowAdmissionDecisionKind.Queued)]
    public async Task A_start_that_will_run_or_waits_its_turn_is_accepted(WorkflowAdmissionDecisionKind kind)
    {
        Decide(new WorkflowAdmissionDecision(_workflowId, kind));

        var result = await Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        result.Result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task A_start_the_run_mode_refuses_answers_409_naming_the_outcome_and_reason()
    {
        Decide(new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = "skipped", Reason = "single_mode_already_running",
        });

        var result = await Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Which;
        conflict.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should()
            .Contain("skipped").And.Contain("single_mode_already_running");
    }

    [Fact]
    public async Task A_start_refused_with_an_exception_rethrows_it_for_the_handler_to_answer()
    {
        var refusal = new WorkflowConcurrencyException(_workflowId, "Queued", "errored", "The queue is full.");
        Decide(new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = "errored", Exception = refusal,
        });

        var act = () => Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        (await act.Should().ThrowAsync<WorkflowConcurrencyException>()).Which.Should().BeSameAs(refusal);
    }

    [Fact]
    public async Task The_input_parameters_the_caller_supplies_reach_the_start()
    {
        Decide(new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
        var body = new ExecuteDebugSessionRequest("""{"count": 3, "label": "porch"}""");

        var result = await Controller().ExecuteDebugSession(_sessionId, body, CancellationToken.None);

        result.Result.Should().BeOfType<AcceptedResult>();
        var inputs = _starts.ReceivedCalls().Single().GetArguments()[2]
            .Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        inputs.Keys.Should().BeEquivalentTo("count", "label");
        ((JsonElement)inputs["label"]!).GetString().Should().Be("porch");
    }

    [Fact]
    public async Task Input_parameters_that_are_not_a_JSON_object_are_refused_before_a_start()
    {
        var result = await Controller().ExecuteDebugSession(_sessionId, new ExecuteDebugSessionRequest("[1, 2]"), CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await _starts.DidNotReceiveWithAnyArgs().StartAsync(default, default, default, default);
    }

    private void Decide(WorkflowAdmissionDecision decision) =>
        _starts.StartAsync(_sessionId, _workflowId, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>()).Returns(decision);

    private static WorkflowDebugStartRouter StartsHere()
    {
        var placement = Substitute.For<IWorkflowRunPlacement>();
        placement.ForWorkflowAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(WorkflowRunPlacement.Here);
        return new WorkflowDebugStartRouter(placement, Substitute.For<IOwnerRouter>(), NullLogger<WorkflowDebugStartRouter>.Instance);
    }

    private WorkflowDebugController Controller() => new(_sessions, _starts, StartsHere())
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _userId.ToString())], "test")),
            },
        },
    };
}

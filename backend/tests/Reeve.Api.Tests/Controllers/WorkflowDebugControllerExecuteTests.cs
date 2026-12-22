using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkflowDebugControllerExecuteTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly IWorkflowDebugSessions _sessions = Substitute.For<IWorkflowDebugSessions>();

    public WorkflowDebugControllerExecuteTests() =>
        _sessions.FindAsync(_sessionId, Arg.Any<CancellationToken>()).Returns(new WorkflowDebugSessionView(
            _sessionId, Guid.NewGuid(), null, _userId, "[]", null, "Idle", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    [Fact]
    public async Task A_start_that_is_started_is_accepted()
    {
        Answer(new WorkflowDebugStart.Started());

        var result = await Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        result.Result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task A_refused_start_answers_409_naming_the_outcome_and_reason()
    {
        Answer(new WorkflowDebugStart.Refused("skipped", "single_mode_already_running"));

        var result = await Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Which;
        conflict.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should()
            .Contain("skipped").And.Contain("single_mode_already_running");
    }

    [Fact]
    public async Task A_session_that_was_already_started_answers_409_naming_its_status()
    {
        Answer(new WorkflowDebugStart.AlreadyStarted("Paused"));

        var result = await Controller().ExecuteDebugSession(_sessionId, null, CancellationToken.None);

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Which;
        conflict.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Contain("Paused");
    }

    [Fact]
    public async Task The_input_parameters_the_caller_supplies_reach_the_start()
    {
        Answer(new WorkflowDebugStart.Started());
        var body = new ExecuteDebugSessionRequest("""{"count": 3, "label": "porch"}""");

        var result = await Controller().ExecuteDebugSession(_sessionId, body, CancellationToken.None);

        result.Result.Should().BeOfType<AcceptedResult>();
        var inputs = _sessions.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IWorkflowDebugSessions.StartAsync)).GetArguments()[1]
            .Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        inputs.Keys.Should().BeEquivalentTo("count", "label");
        ((JsonElement)inputs["label"]!).GetString().Should().Be("porch");
    }

    [Fact]
    public async Task Input_parameters_that_are_not_a_JSON_object_are_refused_before_a_start()
    {
        var result = await Controller().ExecuteDebugSession(_sessionId, new ExecuteDebugSessionRequest("[1, 2]"), CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await _sessions.DidNotReceiveWithAnyArgs().StartAsync(default!, default, default);
    }

    private void Answer(WorkflowDebugStart start) =>
        _sessions.StartAsync(Arg.Any<WorkflowDebugSessionView>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(start);

    private WorkflowDebugController Controller() => new(_sessions)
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

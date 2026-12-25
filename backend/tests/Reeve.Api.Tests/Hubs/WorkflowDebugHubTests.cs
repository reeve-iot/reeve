using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Application.Workflows;

namespace Reeve.Api.Tests.Hubs;

public sealed class WorkflowDebugHubTests
{
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly IWorkflowDebugSessions _sessions = Substitute.For<IWorkflowDebugSessions>();
    private readonly IGroupManager _groups = Substitute.For<IGroupManager>();

    [Fact]
    public async Task A_command_for_a_session_that_is_gone_answers_not_found()
    {
        OwnedBy(null);

        var answer = await Hub().Kill(_sessionId.ToString());

        answer.Should().Be(new WorkflowDebugCommandAnswer("NotFound", null));
    }

    [Fact]
    public async Task A_command_for_a_session_of_another_user_is_refused()
    {
        OwnedBy(Guid.NewGuid());

        var kill = () => Hub().Kill(_sessionId.ToString());

        await kill.Should().ThrowAsync<HubException>().WithMessage("*not the owner*");
        await _sessions.DidNotReceiveWithAnyArgs().CommandAsync(default, default, default, default);
    }

    [Fact]
    public async Task Joining_a_session_that_is_gone_joins_no_group()
    {
        OwnedBy(null);

        var join = () => Hub().JoinDebugSession(_sessionId.ToString());

        await join.Should().ThrowAsync<HubException>();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    private void OwnedBy(Guid? owner) =>
        _sessions.OwnerAsync(_sessionId, Arg.Any<CancellationToken>()).Returns(owner);

    private WorkflowDebugHub Hub()
    {
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("connection-1");
        context.UserIdentifier.Returns(_callerId.ToString());
        return new WorkflowDebugHub(_sessions) { Context = context, Groups = _groups };
    }
}

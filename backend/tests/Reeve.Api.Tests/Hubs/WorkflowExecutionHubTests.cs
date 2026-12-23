using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api.Tests.Hubs;

public sealed class WorkflowExecutionHubTests : IDisposable
{
    private const string ConnectionId = "connection-1";
    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IGroupManager _groups = Substitute.For<IGroupManager>();

    public WorkflowExecutionHubTests()
    {
        _db.Workflows.Add(SeededWorkflow.New(_workflowId, "owned", null, "{}", null, null, isEnabled: true, _ownerId, DateTimeOffset.UtcNow));
        _db.SaveChanges();
        _groups.AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _groups.RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Joining_a_workflow_the_user_owns_joins_the_group()
    {
        var hub = Hub(_ownerId.ToString());

        await hub.JoinWorkflow(_workflowId.ToString());

        await _groups.Received(1).AddToGroupAsync(ConnectionId, WorkflowExecutionHub.GroupName(_workflowId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Joining_a_workflow_of_another_user_is_refused_without_joining_the_group()
    {
        var hub = Hub(Guid.NewGuid().ToString());

        var act = () => hub.JoinWorkflow(_workflowId.ToString());

        await act.Should().ThrowAsync<HubException>();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Joining_an_unknown_workflow_is_refused_without_joining_the_group()
    {
        var unknown = Guid.NewGuid();
        var hub = Hub(_ownerId.ToString());

        var act = () => hub.JoinWorkflow(unknown.ToString());

        await act.Should().ThrowAsync<HubException>();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Joining_without_a_user_or_with_a_malformed_id_joins_no_group()
    {
        var anonymous = () => Hub(null).JoinWorkflow(_workflowId.ToString());
        var malformed = () => Hub(_ownerId.ToString()).JoinWorkflow("not-a-guid");

        await anonymous.Should().ThrowAsync<HubException>();
        await malformed.Should().ThrowAsync<HubException>();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Leaving_leaves_the_group()
    {
        var hub = Hub(_ownerId.ToString());
        await hub.JoinWorkflow(_workflowId.ToString());

        await hub.LeaveWorkflow(_workflowId.ToString());

        await _groups.Received(1).RemoveFromGroupAsync(ConnectionId, WorkflowExecutionHub.GroupName(_workflowId), Arg.Any<CancellationToken>());
    }

    private WorkflowExecutionHub Hub(string? userId)
    {
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns(ConnectionId);
        context.UserIdentifier.Returns(userId);
        return new WorkflowExecutionHub(_db) { Context = context, Groups = _groups };
    }
}

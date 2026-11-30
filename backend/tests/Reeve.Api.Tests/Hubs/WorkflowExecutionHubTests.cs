using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Services;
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
    private readonly InMemoryWatcherRegistry _registry = new();
    private readonly IGroupManager _groups = Substitute.For<IGroupManager>();
    private readonly CancellationTokenSource _aborted = new();

    public WorkflowExecutionHubTests()
    {
        _db.Workflows.Add(SeededWorkflow.New(_workflowId, "owned", null, "{}", null, null, isEnabled: true, _ownerId, DateTimeOffset.UtcNow));
        _db.SaveChanges();
        _groups.AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _groups.RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _db.Dispose();
        _aborted.Dispose();
    }

    [Fact]
    public async Task Joining_a_workflow_the_user_owns_registers_the_watcher_and_adds_the_group()
    {
        var hub = Hub(_ownerId.ToString());

        await hub.JoinWorkflow(_workflowId.ToString());

        _registry.HasWatchers(_workflowId).Should().BeTrue();
        await _groups.Received(1).AddToGroupAsync(ConnectionId, WorkflowExecutionHub.GroupName(_workflowId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Joining_a_workflow_of_another_user_is_refused_before_anything_is_registered()
    {
        var hub = Hub(Guid.NewGuid().ToString());

        var act = () => hub.JoinWorkflow(_workflowId.ToString());

        await act.Should().ThrowAsync<HubException>();
        _registry.HasWatchers(_workflowId).Should().BeFalse();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Joining_an_unknown_workflow_is_refused_before_anything_is_registered()
    {
        var unknown = Guid.NewGuid();
        var hub = Hub(_ownerId.ToString());

        var act = () => hub.JoinWorkflow(unknown.ToString());

        await act.Should().ThrowAsync<HubException>();
        _registry.HasWatchers(unknown).Should().BeFalse();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Joining_without_a_user_or_with_a_malformed_id_registers_nothing()
    {
        var anonymous = () => Hub(null).JoinWorkflow(_workflowId.ToString());
        var malformed = () => Hub(_ownerId.ToString()).JoinWorkflow("not-a-guid");

        await anonymous.Should().ThrowAsync<HubException>();
        await malformed.Should().ThrowAsync<HubException>();
        _registry.HasWatchers(_workflowId).Should().BeFalse();
        await _groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_failing_group_add_rolls_the_watcher_back_and_rethrows()
    {
        _groups.AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("backplane down")));
        var hub = Hub(_ownerId.ToString());

        var act = () => hub.JoinWorkflow(_workflowId.ToString());

        await act.Should().ThrowAsync<InvalidOperationException>();
        _registry.HasWatchers(_workflowId).Should().BeFalse("a failed join must not leave the workflow counted as watched");
    }

    [Fact]
    public async Task A_join_that_finishes_after_the_connection_aborted_leaves_no_watcher_behind()
    {
        var hub = Hub(_ownerId.ToString());
        _groups.AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { _aborted.Cancel(); return Task.CompletedTask; });

        await hub.JoinWorkflow(_workflowId.ToString());

        _registry.HasWatchers(_workflowId).Should().BeFalse();
        await _groups.Received(1).RemoveFromGroupAsync(ConnectionId, WorkflowExecutionHub.GroupName(_workflowId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leaving_removes_the_watcher_and_the_group_membership()
    {
        var hub = Hub(_ownerId.ToString());
        await hub.JoinWorkflow(_workflowId.ToString());

        await hub.LeaveWorkflow(_workflowId.ToString());

        _registry.HasWatchers(_workflowId).Should().BeFalse();
        await _groups.Received(1).RemoveFromGroupAsync(ConnectionId, WorkflowExecutionHub.GroupName(_workflowId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leaving_keeps_the_workflow_watched_while_another_connection_remains()
    {
        await _registry.AddAsync(_workflowId, "connection-2");
        var hub = Hub(_ownerId.ToString());
        await hub.JoinWorkflow(_workflowId.ToString());

        await hub.LeaveWorkflow(_workflowId.ToString());

        _registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task Disconnecting_without_leaving_removes_every_workflow_the_connection_watched()
    {
        var second = Guid.NewGuid();
        _db.Workflows.Add(SeededWorkflow.New(second, "second", null, "{}", null, null, isEnabled: true, _ownerId, DateTimeOffset.UtcNow));
        await _db.SaveChangesAsync();
        var hub = Hub(_ownerId.ToString());
        await hub.JoinWorkflow(_workflowId.ToString());
        await hub.JoinWorkflow(second.ToString());

        await hub.OnDisconnectedAsync(null);

        _registry.HasWatchers(_workflowId).Should().BeFalse();
        _registry.HasWatchers(second).Should().BeFalse();
    }

    [Fact]
    public async Task Disconnecting_leaves_other_connections_watching()
    {
        await _registry.AddAsync(_workflowId, "connection-2");
        var hub = Hub(_ownerId.ToString());
        await hub.JoinWorkflow(_workflowId.ToString());

        await hub.OnDisconnectedAsync(null);

        _registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    private WorkflowExecutionHub Hub(string? userId)
    {
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns(ConnectionId);
        context.UserIdentifier.Returns(userId);
        context.ConnectionAborted.Returns(_aborted.Token);
        return new WorkflowExecutionHub(_db, _registry) { Context = context, Groups = _groups };
    }
}

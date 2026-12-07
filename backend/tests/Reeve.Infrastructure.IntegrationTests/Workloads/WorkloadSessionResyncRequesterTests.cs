using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadSessionResyncRequesterTests
{
    private static readonly DateTimeOffset At = new(2026, 8, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_workload_owned_by_the_enabled_instance_is_asked_to_reconnect_and_no_other()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var enabledInstanceId = Guid.NewGuid();
        var otherInstanceId = Guid.NewGuid();

        var ownedA = Guid.NewGuid();
        var ownedB = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        db.Workloads().WorkloadInstances.AddRange(
            WorkloadInstance.Create(ownedA, enabledInstanceId, "acme/adapter", "simulator", At),
            WorkloadInstance.Create(ownedB, enabledInstanceId, "acme/adapter", "companion", At),
            WorkloadInstance.Create(foreign, otherInstanceId, "acme/adapter", "simulator", At));
        await db.SaveAllAsync();

        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.SendFrameAsync(Arg.Any<Guid>(), Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        var requester = new WorkloadSessionResyncRequester(
            WorkloadsTestContext.For(db), registry, NullLogger<WorkloadSessionResyncRequester>.Instance);

        var accepted = await requester.RequestResyncAsync(enabledInstanceId, CancellationToken.None);

        accepted.Should().Be(2);
        await registry.Received(1).SendFrameAsync(
            ownedA, Arg.Is<SessionEnvelope>(e => e.Type == SessionFrameType.Close), Arg.Any<CancellationToken>());
        await registry.Received(1).SendFrameAsync(
            ownedB, Arg.Is<SessionEnvelope>(e => e.Type == SessionFrameType.Close), Arg.Any<CancellationToken>());
        await registry.DidNotReceive().SendFrameAsync(
            foreign, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task One_unreachable_session_neither_stops_the_others_nor_fails_the_enable()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        var faulting = Guid.NewGuid();
        var offline = Guid.NewGuid();
        var live = Guid.NewGuid();
        db.Workloads().WorkloadInstances.AddRange(
            WorkloadInstance.Create(faulting, instanceId, "acme/adapter", "a", At),
            WorkloadInstance.Create(offline, instanceId, "acme/adapter", "b", At),
            WorkloadInstance.Create(live, instanceId, "acme/adapter", "c", At));
        await db.SaveAllAsync();

        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.SendFrameAsync(faulting, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("socket faulted"));
        registry.SendFrameAsync(offline, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));
        registry.SendFrameAsync(live, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        var requester = new WorkloadSessionResyncRequester(
            WorkloadsTestContext.For(db), registry, NullLogger<WorkloadSessionResyncRequester>.Instance);

        var act = async () => await requester.RequestResyncAsync(instanceId, CancellationToken.None);
        var accepted = await act.Should().NotThrowAsync();
        accepted.Subject.Should().Be(1, "only the live session accepted; the other two are counted as not delivered");

        await registry.Received(1).SendFrameAsync(live, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_session_a_peer_replica_holds_is_left_to_that_peer()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        var heldHere = Guid.NewGuid();
        var heldByPeer = Guid.NewGuid();
        db.Workloads().WorkloadInstances.AddRange(
            WorkloadInstance.Create(heldHere, instanceId, "acme/adapter", "a", At),
            WorkloadInstance.Create(heldByPeer, instanceId, "acme/adapter", "b", At));
        await db.SaveAllAsync();

        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.GetLocalityAsync(heldHere, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Local));
        registry.GetLocalityAsync(heldByPeer, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Remote));
        registry.SendFrameAsync(Arg.Any<Guid>(), Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        var requester = new WorkloadSessionResyncRequester(
            WorkloadsTestContext.For(db), registry, NullLogger<WorkloadSessionResyncRequester>.Instance);

        var accepted = await requester.RequestResyncAsync(instanceId, CancellationToken.None);

        accepted.Should().Be(1);
        await registry.Received(1).SendFrameAsync(heldHere, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>());
        await registry.DidNotReceive().SendFrameAsync(heldByPeer, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_socket_held_here_after_its_presence_was_evicted_is_asked_to_reconnect()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        var evictedButHeld = Guid.NewGuid();
        var offline = Guid.NewGuid();
        db.Workloads().WorkloadInstances.AddRange(
            WorkloadInstance.Create(evictedButHeld, instanceId, "acme/adapter", "a", At),
            WorkloadInstance.Create(offline, instanceId, "acme/adapter", "b", At));
        await db.SaveAllAsync();

        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.GetLocalityAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.NoSession));
        registry.SendFrameAsync(evictedButHeld, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));
        registry.SendFrameAsync(offline, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        var requester = new WorkloadSessionResyncRequester(
            WorkloadsTestContext.For(db), registry, NullLogger<WorkloadSessionResyncRequester>.Instance);

        var accepted = await requester.RequestResyncAsync(instanceId, CancellationToken.None);

        accepted.Should().Be(1, "only the socket still held here takes the close; the offline workload has nothing to deliver to");
        await registry.Received(1).SendFrameAsync(
            evictedButHeld, Arg.Is<SessionEnvelope>(e => e.Type == SessionFrameType.Close), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_instance_that_owns_no_workload_sends_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var registry = Substitute.For<IWorkloadSessionRegistry>();

        var requester = new WorkloadSessionResyncRequester(
            WorkloadsTestContext.For(db), registry, NullLogger<WorkloadSessionResyncRequester>.Instance);

        var accepted = await requester.RequestResyncAsync(Guid.NewGuid(), CancellationToken.None);

        accepted.Should().Be(0);
        await registry.DidNotReceiveWithAnyArgs().SendFrameAsync(default, default!, default);
    }
}

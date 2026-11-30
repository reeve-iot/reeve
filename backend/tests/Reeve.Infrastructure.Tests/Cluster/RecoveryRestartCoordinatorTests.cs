using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class RecoveryRestartCoordinatorTests
{
    private const string Self = "reeve-backend-0";
    private const string Peer = "reeve-backend-1";

    private sealed class RecordingTerminator : IRecoveryHostTerminator
    {
        public int StopCount { get; private set; }

        public void ScheduleStop(string reason) => StopCount++;
    }

    private static readonly ReplicaProcess PeerProcess = new("mqtt-reeve-backend-1", Guid.NewGuid());
    private static readonly ReplicaProcess LocalProcess = new("mqtt-reeve-backend-0", Guid.NewGuid());

    private sealed class Harness
    {
        public required RecoveryRestartCoordinator Coordinator { get; init; }
        public required RecordingTerminator Terminator { get; init; }
        public required IReplicaBootStateStore Store { get; init; }
        public required IRunningReplicas Running { get; init; }
        public required IReplicaRequestRelay Relay { get; init; }
    }

    private static Harness Build(string selfId = Self, ReplicaRelayOutcome? peerAnswer = null,
        string membershipSelfId = Self, string[]? running = null, IDeploymentCapabilities? capabilities = null)
    {
        var store = Substitute.For<IReplicaBootStateStore>();
        store.ResetFailuresAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var roster = Substitute.For<IRunningReplicas>();
        SetRunning(roster, running ?? [Self, Peer]);
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.SendToReplicaAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(peerAnswer ?? new ReplicaRelayOutcome.Answered(Peer));
        var terminator = new RecordingTerminator();

        return new Harness
        {
            Coordinator = new RecoveryRestartCoordinator(
                new RecoveryReplicaIdentity(selfId),
                Identity(membershipSelfId),
                store,
                roster,
                relay,
                terminator,
                capabilities ?? DeploymentCapabilities.All,
                NullLogger<RecoveryRestartCoordinator>.Instance),
            Terminator = terminator,
            Store = store,
            Running = roster,
            Relay = relay,
        };
    }

    private static void SetRunning(IRunningReplicas roster, params string[] ids) =>
        roster.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(ids.ToHashSet()));

    private static IReplicaIdentity Identity(string id)
    {
        var value = Substitute.For<IReplicaIdentity>();
        value.ReplicaId.Returns(id);
        return value;
    }

    private static Task<ReplicaRelayOutcome> SentToPeer(IReplicaRequestRelay relay) =>
        relay.Received(1).SendToReplicaAsync(
            Peer, RecoveryRestartCoordinator.RestartRequestKind, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());

    private static Task<ReplicaRelayOutcome> SentNothing(IReplicaRequestRelay relay) =>
        relay.DidNotReceive().SendToReplicaAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());

    private static string RequestFor(string target) =>
        JsonSerializer.Serialize(new RecoveryRestartRequest(target, "test"), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task A_restart_is_refused_and_nothing_is_stopped_or_sent_while_host_operations_is_switched_off()
    {
        var h = Build(capabilities: DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        var local = () => h.Coordinator.RequestRestartAsync(Self);
        var peer = () => h.Coordinator.RequestRestartAsync(Peer);

        (await local.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("host-operations");
        (await peer.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("host-operations");
        h.Terminator.StopCount.Should().Be(0);
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task A_restart_a_peer_relays_is_carried_out_while_host_operations_is_switched_off()
    {
        var h = Build(capabilities: DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        await h.Coordinator.HandleRestartRequestAsync(RequestFor(Self), CancellationToken.None);

        h.Terminator.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task A_local_restart_stops_the_host_while_host_operations_is_on()
    {
        var h = Build();

        await h.Coordinator.RequestRestartAsync(Self);

        h.Terminator.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task A_system_caller_restarts_while_host_operations_is_switched_off()
    {
        var h = Build(capabilities: DeploymentCapabilities.Off(CapabilitySwitches.HostOperations));

        await h.Coordinator.RequestRestartAsync(Self, caller: CapabilityCaller.System);

        h.Terminator.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task A_peer_that_confirms_is_reported_restarted_and_this_replica_keeps_running()
    {
        var h = Build();

        var outcome = await h.Coordinator.RequestRestartAsync(Peer);

        outcome.Should().Be(new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.RemoteRestartAcknowledged, Peer));
        h.Terminator.StopCount.Should().Be(0, "the replica serving the request must never be the one that goes down");
        await SentToPeer(h.Relay);
        await h.Store.DidNotReceive().ResetFailuresAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<ReplicaRelayOutcome, RecoveryRestartOutcomeKind> UnconfirmedAnswers => new()
    {
        { new ReplicaRelayOutcome.TargetGone(), RecoveryRestartOutcomeKind.ReplicaNotRunning },
        { new ReplicaRelayOutcome.NotTaken(), RecoveryRestartOutcomeKind.TargetUnreachable },
        { new ReplicaRelayOutcome.NoAnswer(), RecoveryRestartOutcomeKind.TargetNoAnswer },
        { new ReplicaRelayOutcome.Failed(), RecoveryRestartOutcomeKind.TargetFailed },
        { new ReplicaRelayOutcome.Answered("reeve-backend-7"), RecoveryRestartOutcomeKind.ReplicaNotRunning },
    };

    [Theory]
    [MemberData(nameof(UnconfirmedAnswers))]
    public async Task A_peer_restart_the_peer_did_not_confirm_is_never_reported_as_done(
        ReplicaRelayOutcome answer, RecoveryRestartOutcomeKind expected)
    {
        var h = Build(peerAnswer: answer);

        var outcome = await h.Coordinator.RequestRestartAsync(Peer);

        outcome.Kind.Should().Be(expected);
        h.Terminator.StopCount.Should().Be(0);
    }

    [Theory]
    [InlineData("no-such-replica")]
    [InlineData("*")]
    [InlineData("all")]
    public async Task An_id_no_running_replica_has_is_refused_without_resetting_or_sending_anything(string requested)
    {
        var h = Build();

        var outcome = await h.Coordinator.RequestRestartAsync(requested);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.ReplicaNotRunning);
        h.Terminator.StopCount.Should().Be(0);
        await h.Store.DidNotReceive().ResetFailuresAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task An_unreadable_roster_is_reported_as_unreachable_not_as_an_unknown_replica()
    {
        var h = Build();
        h.Running.ReadAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlySet<string>>(_ => throw new TimeoutException("slow"));

        var outcome = await h.Coordinator.RequestRestartAsync(Peer);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.TargetUnreachable);
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task A_peer_the_roster_does_not_list_as_running_is_refused_and_not_asked()
    {
        var h = Build(running: [Self]);

        var outcome = await h.Coordinator.RequestRestartAsync(Peer);

        outcome.Should().Be(new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.ReplicaNotRunning, Peer));
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task Omitting_the_replica_id_on_a_lone_replica_targets_this_replica_and_resets_its_own_row()
    {
        var h = Build(running: [Self]);

        var outcome = await h.Coordinator.RequestRestartAsync(null);

        outcome.Should().Be(new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.LocalRestartScheduled, Self));
        h.Terminator.StopCount.Should().Be(1);
        await h.Store.Received(1).ResetFailuresAsync(Self, Arg.Any<CancellationToken>());
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task Omitting_the_replica_id_restarts_this_replica_when_the_roster_is_empty()
    {
        var h = Build(running: []);

        var outcome = await h.Coordinator.RequestRestartAsync(null);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.LocalRestartScheduled);
        h.Terminator.StopCount.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Omitting_the_replica_id_with_a_running_peer_is_refused_and_stops_nothing(string? requested)
    {
        var h = Build();

        var outcome = await h.Coordinator.RequestRestartAsync(requested);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.TargetRequired);
        h.Terminator.StopCount.Should().Be(0);
        await h.Store.DidNotReceive().ResetFailuresAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task Omitting_the_replica_id_is_refused_when_the_only_running_replica_is_a_peer()
    {
        var h = Build(running: [Peer]);

        var outcome = await h.Coordinator.RequestRestartAsync(null);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.TargetRequired);
        h.Terminator.StopCount.Should().Be(0);
    }

    [Fact]
    public async Task Omitting_the_replica_id_with_an_unreadable_roster_is_unreachable_and_stops_nothing()
    {
        var h = Build();
        h.Running.ReadAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlySet<string>>(_ => throw new InvalidOperationException("database unavailable"));

        var outcome = await h.Coordinator.RequestRestartAsync(null);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.TargetUnreachable);
        h.Terminator.StopCount.Should().Be(0);
    }

    [Fact]
    public async Task An_unnamed_restart_matches_membership_identity_when_recovery_identity_differs()
    {
        var h = Build(membershipSelfId: "reeve-backend-0-0123456789abcdef", running: ["reeve-backend-0-0123456789abcdef"]);

        var outcome = await h.Coordinator.RequestRestartAsync(null);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.LocalRestartScheduled);
        h.Terminator.StopCount.Should().Be(1);
    }

    [Fact]
    public async Task Naming_this_replica_above_one_replica_restarts_it()
    {
        var h = Build();

        var outcome = await h.Coordinator.RequestRestartAsync(Self);

        outcome.Should().Be(new RecoveryRestartOutcome(RecoveryRestartOutcomeKind.LocalRestartScheduled, Self));
        h.Terminator.StopCount.Should().Be(1);
        await h.Store.Received(1).ResetFailuresAsync(Self, Arg.Any<CancellationToken>());
        await SentNothing(h.Relay);
    }

    [Fact]
    public async Task A_request_naming_this_replica_resets_its_own_streak_stops_it_and_answers_with_its_id()
    {
        var h = Build();

        var answer = await h.Coordinator.HandleRestartRequestAsync(RequestFor(Self), CancellationToken.None);

        answer.Should().Be(Self);
        h.Terminator.StopCount.Should().Be(1);
        await h.Store.Received(1).ResetFailuresAsync(Self, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_that_cannot_reset_its_streak_does_not_stop()
    {
        var h = Build();
        h.Store.ResetFailuresAsync(Self, Arg.Any<CancellationToken>()).Returns<bool>(_ => throw new InvalidOperationException("db down"));

        var act = () => h.Coordinator.HandleRestartRequestAsync(RequestFor(Self), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        h.Terminator.StopCount.Should().Be(0);
    }

    [Theory]
    [InlineData(Peer)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    public async Task A_request_that_does_not_name_this_replica_exactly_stops_nothing(string target)
    {
        var h = Build();

        var answer = await h.Coordinator.HandleRestartRequestAsync(RequestFor(target), CancellationToken.None);

        answer.Should().Be(Self, "the sender compares the answer with the replica it meant");
        h.Terminator.StopCount.Should().Be(0);
        await h.Store.DidNotReceive().ResetFailuresAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_request_answered_by_the_wrong_process_is_not_reported_as_the_targets_restart()
    {
        var wrong = Build(selfId: "reeve-backend-7");
        var answer = await wrong.Coordinator.HandleRestartRequestAsync(RequestFor(Peer), CancellationToken.None);
        var sender = Build(peerAnswer: new ReplicaRelayOutcome.Answered(answer));

        var outcome = await sender.Coordinator.RequestRestartAsync(Peer);

        outcome.Kind.Should().Be(RecoveryRestartOutcomeKind.ReplicaNotRunning);
        wrong.Terminator.StopCount.Should().Be(0);
    }
}

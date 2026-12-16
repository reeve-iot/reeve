using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using static Reeve.Infrastructure.Tests.Cluster.ReplicaRunningTests;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ClusterAskReplicaRequestRelayTests : IDisposable
{
    private const string Kind = "test.echo";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly FakeTimeProvider time = new();
    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly RoutingAsk ask = new();
    private readonly ReeveMemberAskDispatcher localDispatcher;
    private readonly ReeveMemberAskDispatcher targetDispatcher;
    private readonly ReplicaProcessIdentity targetIdentity;
    private readonly ClusterAskReplicaRequestRelay relay;

    public ClusterAskReplicaRequestRelayTests()
    {
        var localIdentity = Identity("a");
        targetIdentity = Identity("b");
        localDispatcher = Dispatcher(localIdentity);
        targetDispatcher = Dispatcher(targetIdentity);
        ask.Targets["b"] = targetDispatcher;
        relay = new ClusterAskReplicaRequestRelay(
            localIdentity, localDispatcher, new ReplicaRelayEnvelope(keys), new Lazy<IClusterAsk>(() => ask), status, time,
            NullLogger<ClusterAskReplicaRequestRelay>.Instance);
        RosterIs(Member("a", "active", true), Member("b", "active", true));
    }

    public void Dispose()
    {
        localDispatcher.Dispose();
        targetDispatcher.Dispose();
    }

    private ReplicaProcess Target => targetIdentity.Local;

    [Fact]
    public async Task A_running_target_runs_the_request_and_its_answer_comes_back()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult("echo:" + body));

        var outcome = await relay.SendAsync(Target, Kind, "hello", Budget, CancellationToken.None);

        outcome.Should().Be(new ReplicaRelayOutcome.Answered("echo:hello"));
        ask.Timeouts.Should().Equal(Budget + ClusterAskReplicaRequestRelay.AskShare);
    }

    [Fact]
    public async Task A_request_for_an_earlier_process_of_a_running_replica_is_answered_gone()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        var outcome = await relay.SendAsync(new ReplicaProcess("b", Guid.NewGuid()), Kind, "x", Budget, CancellationToken.None);

        outcome.Should().BeOfType<ReplicaRelayOutcome.TargetGone>();
        ask.Timeouts.Should().HaveCount(1, "the replica runs, so it is asked and its current process answers");
    }

    [Fact]
    public async Task A_fenced_target_is_asked_and_its_busy_answer_never_adopts()
    {
        RosterIs(Member("a", "active", true), Member("b", "fenced", false));
        await targetDispatcher.StoppingAsync(CancellationToken.None);

        var outcome = await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None);

        outcome.Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
        ask.Timeouts.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    public async Task A_target_that_is_not_running_is_gone_without_an_ask(string state, bool leaseValid)
    {
        RosterIs(Member("a", "active", true), Member("b", state, leaseValid));

        (await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None)).Should().BeOfType<ReplicaRelayOutcome.TargetGone>();
        ask.Timeouts.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_process_of_this_replica_is_gone_without_a_roster_read_or_an_ask()
    {
        (await relay.SendAsync(new ReplicaProcess("a", Guid.NewGuid()), Kind, "x", Budget, CancellationToken.None))
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();

        await status.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());
        ask.Timeouts.Should().BeEmpty();
    }

    [Fact]
    public async Task This_process_is_refused()
    {
        var send = () => relay.SendAsync(relay.Local, Kind, "x", Budget, CancellationToken.None);

        await send.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_roster_that_fails_is_not_taken_and_asks_nobody()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns<Task<ClusterStatusRead>>(_ => throw new TimeoutException("db"));

        (await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None)).Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
        ask.Timeouts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_roster_read_past_its_bound_is_not_taken()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(call => Hang(call.Arg<CancellationToken>()));

        var send = relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None);
        time.Advance(ClusterAskReplicaRequestRelay.RosterBound);

        (await send.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeOfType<ReplicaRelayOutcome.NotTaken>();
        ask.Timeouts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_that_cancels_during_the_roster_read_gets_the_cancellation()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(call => Hang(call.Arg<CancellationToken>()));
        using var caller = new CancellationTokenSource();

        var send = relay.SendAsync(Target, Kind, "x", Budget, caller.Token);
        await caller.CancelAsync();

        await send.Awaiting(s => s.WaitAsync(TimeSpan.FromSeconds(10))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_caller_that_cancels_during_the_ask_gets_the_cancellation_not_an_outcome()
    {
        using var caller = new CancellationTokenSource();
        ask.Result = _ =>
        {
            caller.Cancel();
            return AskResult.NotTaken;
        };

        var send = () => relay.SendAsync(Target, Kind, "x", Budget, caller.Token);

        await send.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(AskOutcome.TakenUnanswered, typeof(ReplicaRelayOutcome.NoAnswer))]
    [InlineData(AskOutcome.OwnerLost, typeof(ReplicaRelayOutcome.NoAnswer))]
    [InlineData(AskOutcome.NotTaken, typeof(ReplicaRelayOutcome.NotTaken))]
    [InlineData(AskOutcome.NoOwner, typeof(ReplicaRelayOutcome.NotTaken))]
    public async Task An_unanswered_ask_maps_to_its_outcome(AskOutcome libraryOutcome, Type expected)
    {
        ask.Result = _ => libraryOutcome switch
        {
            AskOutcome.TakenUnanswered => AskResult.TakenUnanswered,
            AskOutcome.OwnerLost => AskResult.OwnerLost,
            AskOutcome.NoOwner => AskResult.NoOwner,
            _ => AskResult.NotTaken,
        };

        (await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None)).Should().BeOfType(expected);
    }

    [Fact]
    public async Task An_answer_sealed_for_another_request_or_a_library_error_is_failed()
    {
        var envelope = new ReplicaRelayEnvelope(keys);
        ask.Result = _ => AskResult.Answered(envelope.SealAnswer(new ReplicaRelayAnswer(Guid.NewGuid(), ReplicaRelayStatus.Ok, "x")));
        (await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None)).Should().BeOfType<ReplicaRelayOutcome.Failed>();

        ask.Result = _ => AskResult.AnsweredWithError("boom");
        (await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None)).Should().BeOfType<ReplicaRelayOutcome.Failed>();
    }

    [Fact]
    public async Task A_replica_addressed_send_carries_no_process_check_and_reads_no_roster()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        (await relay.SendToReplicaAsync("b", Kind, "x", Budget, CancellationToken.None))
            .Should().Be(new ReplicaRelayOutcome.Answered("x"));
        new ReplicaRelayEnvelope(keys).OpenRequest(ask.Requests.Single())!.ExpectedProcess.Should().BeNull();
        await status.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_process_addressed_send_carries_the_target_process()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None);

        new ReplicaRelayEnvelope(keys).OpenRequest(ask.Requests.Single())!.ExpectedProcess.Should().Be(Target.ProcessId);
    }

    [Fact]
    public async Task A_send_with_a_take_budget_bounds_the_take_and_one_without_waits_its_answer_budget()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        await relay.SendAsync(Target, Kind, "x", Budget, TimeSpan.FromSeconds(5), CancellationToken.None);
        await relay.SendAsync(Target, Kind, "x", Budget, CancellationToken.None);

        ask.TakeTimeouts.Should().Equal(TimeSpan.FromSeconds(5), null);
    }

    [Fact]
    public async Task A_send_that_skips_the_roster_asks_a_member_the_roster_would_not_have_listed()
    {
        RosterIs(Member("a", "active", true), Member("b", "draining", true));
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult("echo:" + body));

        var outcome = await relay.SendWithoutRosterAsync(Target, Kind, "hi", Budget, TimeSpan.FromSeconds(5), CancellationToken.None);

        outcome.Should().Be(new ReplicaRelayOutcome.Answered("echo:hi"));
        await status.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());
        ask.Timeouts.Should().Equal(Budget + ClusterAskReplicaRequestRelay.AskShare);
        ask.TakeTimeouts.Should().Equal(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_send_that_skips_the_roster_still_names_the_process_so_another_process_answers_gone()
    {
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        var outcome = await relay.SendWithoutRosterAsync(
            new ReplicaProcess("b", Guid.NewGuid()), Kind, "x", Budget, TimeSpan.FromSeconds(5), CancellationToken.None);

        outcome.Should().BeOfType<ReplicaRelayOutcome.TargetGone>();
        ask.Timeouts.Should().HaveCount(1);
        new ReplicaRelayEnvelope(keys).OpenRequest(ask.Requests.Single())!.ExpectedProcess.Should().NotBeNull();
    }

    [Fact]
    public async Task A_send_that_skips_the_roster_refuses_this_process_and_answers_gone_for_another_process_of_this_replica()
    {
        var local = () => relay.SendWithoutRosterAsync(relay.Local, Kind, "x", Budget, TimeSpan.FromSeconds(5), CancellationToken.None);
        await local.Should().ThrowAsync<ArgumentException>();

        (await relay.SendWithoutRosterAsync(new ReplicaProcess("a", Guid.NewGuid()), Kind, "x", Budget, TimeSpan.FromSeconds(5), CancellationToken.None))
            .Should().BeOfType<ReplicaRelayOutcome.TargetGone>();
        ask.Timeouts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_that_cancels_a_send_that_skips_the_roster_gets_the_cancellation()
    {
        using var caller = new CancellationTokenSource();
        ask.Result = _ =>
        {
            caller.Cancel();
            return AskResult.NotTaken;
        };

        var send = () => relay.SendWithoutRosterAsync(Target, Kind, "x", Budget, TimeSpan.FromSeconds(5), caller.Token);

        await send.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void The_relay_gives_the_sizes_its_envelope_seals()
    {
        var envelope = new ReplicaRelayEnvelope(keys);
        var sealing = new ClusterAskReplicaRequestRelay(
            Identity("a"), localDispatcher, envelope, new Lazy<IClusterAsk>(() => ask), status, time, NullLogger<ClusterAskReplicaRequestRelay>.Instance);

        sealing.RequestSize(Kind, "payload", true).Should().Be(envelope.SealedRequestSize(Kind, "payload", true));
        sealing.AnswerSize("payload").Should().Be(envelope.SealedAnswerSize("payload"));
    }

    [Fact]
    public async Task Live_peers_are_the_running_members_other_than_this_one()
    {
        RosterIs(Member("a", "active", true), Member("b", "fenced", false), Member("c", "draining", true), Member("d", "active", false));

        (await relay.ListLivePeersAsync()).Should().Equal("b");
    }

    [Fact]
    public async Task Live_peers_past_the_roster_bound_throw_a_timeout()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(call => Hang(call.Arg<CancellationToken>()));

        var list = relay.ListLivePeersAsync();
        time.Advance(ClusterAskReplicaRequestRelay.RosterBound);

        await list.Awaiting(l => l.WaitAsync(TimeSpan.FromSeconds(10))).Should().ThrowAsync<TimeoutException>();
    }

    private void RosterIs(params ClusterMemberStatus[] members) =>
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Roster(members));

    private static async Task<ClusterStatusRead> Hang(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public async Task A_request_for_a_key_reaches_the_key_s_owner_and_its_answer_comes_back()
    {
        ask.Owners[("plugin-pool-host", "garage")] = targetDispatcher;
        using var _ = targetDispatcher.Handle(Kind, (body, _) => Task.FromResult("echo:" + body));

        var outcome = await relay.SendToOwnerAsync("plugin-pool-host", "garage", Kind, "hello", Budget, CancellationToken.None);

        outcome.Should().Be(new ReplicaRelayOutcome.Answered("echo:hello"));
        ask.Keys.Should().Equal(("plugin-pool-host", "garage"));
        ask.Timeouts.Should().Equal(Budget + ClusterAskReplicaRequestRelay.AskShare);
    }

    [Fact]
    public async Task A_key_that_no_owner_holds_ends_as_not_taken()
    {
        var outcome = await relay.SendToOwnerAsync("plugin-pool-host", "garage", Kind, "hello", Budget, CancellationToken.None);

        outcome.Should().BeOfType<ReplicaRelayOutcome.NotTaken>("nothing ran, so the request may be sent again");
    }

    [Fact]
    public async Task An_owner_that_lost_the_key_after_taking_the_request_ends_with_no_answer()
    {
        ask.Result = _ => AskResult.OwnerLost;

        var outcome = await relay.SendToOwnerAsync("plugin-pool-host", "garage", Kind, "hello", Budget, CancellationToken.None);

        outcome.Should().BeOfType<ReplicaRelayOutcome.NoAnswer>("the owner took the request, so it may have run");
    }

    private static ReplicaProcessIdentity Identity(string replicaId)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(replicaId);
        return new ReplicaProcessIdentity(replica);
    }

    private ReeveMemberAskDispatcher Dispatcher(ReplicaProcessIdentity identity) => new(
        identity, new ReplicaRelayEnvelope(keys), Options.Create(new HostOptions()), NullLogger<ReeveMemberAskDispatcher>.Instance);

    private sealed class RoutingAsk : IClusterAsk
    {
        public Dictionary<string, ReeveMemberAskDispatcher> Targets { get; } = new();

        public List<TimeSpan> Timeouts { get; } = [];

        public List<TimeSpan?> TakeTimeouts { get; } = [];

        public List<ReadOnlyMemory<byte>> Requests { get; } = [];

        public Func<ReadOnlyMemory<byte>, AskResult>? Result { get; set; }

        public Dictionary<(string Kind, string Key), ReeveMemberAskDispatcher> Owners { get; } = new();

        public List<(string Kind, string Key)> Keys { get; } = [];

        public async Task<AskResult> AskAsync(string kind, string key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Keys.Add((kind, key));
            Timeouts.Add(timeout);
            Requests.Add(request);
            if (Result is { } result)
                return result(request);
            if (!Owners.TryGetValue((kind, key), out var owner))
                return AskResult.NoOwner;
            return AskResult.Answered(await owner.HandleAsync(new AskRequest(kind, key, request), cancellationToken));
        }

        public Task<AskResult> AskMemberAsync(string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, TimeSpan takeTimeout, CancellationToken cancellationToken = default)
        {
            TakeTimeouts.Add(takeTimeout);
            return Ask(replicaId, request, timeout, cancellationToken);
        }

        public Task<AskResult> AskMemberAsync(string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            TakeTimeouts.Add(null);
            return Ask(replicaId, request, timeout, cancellationToken);
        }

        private async Task<AskResult> Ask(string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Timeouts.Add(timeout);
            Requests.Add(request);
            if (Result is { } result)
                return result(request);
            if (!Targets.TryGetValue(replicaId, out var target))
                return AskResult.NotTaken;
            return AskResult.Answered(await target.HandleAsync(new AskRequest(null, null, request), cancellationToken));
        }
    }
}

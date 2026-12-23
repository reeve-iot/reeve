using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

public sealed class WorkloadSessionRegistryTests
{
    private static readonly Guid Workload = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly AdapterCommand Command = new("turnOn", Guid.NewGuid(), """{"secret":"4711"}""");

    private static readonly AdapterSessionLocation Here = new AdapterSessionLocation.Here();
    private static readonly AdapterSessionLocation Nowhere = new AdapterSessionLocation.Nowhere();
    private static readonly AdapterSessionLocation NotKnownYet = new AdapterSessionLocation.NotKnownYet();

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Replicas cluster = new();

    [Fact]
    public async Task A_session_is_here_on_its_replica_and_at_that_replica_for_the_others()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await b.Registry.LocateAsync(Workload)).Should().Be(Nowhere);

        var session = await b.ConnectAsync(Workload);

        (await b.Registry.LocateAsync(Workload)).Should().Be(Here);
        (await a.Registry.LocateAsync(Workload)).Should().Be(At("b"));
        (await a.Registry.GetSessionAsync(Workload)).Should().Be(session.Info);

        await b.Registry.RemoveAsync(Workload, session.SessionId);

        (await b.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
    }

    [Fact]
    public async Task A_replica_that_starts_finds_the_sessions_the_others_already_hold()
    {
        var a = cluster.Join("a");
        var session = await a.ConnectAsync(Workload);

        var b = cluster.Join("b");

        (await b.Registry.GetSessionAsync(Workload)).Should().Be(session.Info);
    }

    [Fact]
    public async Task While_the_grain_does_not_answer_a_session_is_not_known_except_on_the_replica_that_holds_it()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        await a.ConnectAsync(Workload);
        cluster.Unreachable = new TimeoutException("The grain does not answer.");

        (await a.Registry.LocateAsync(Workload)).Should().Be(Here);
        (await b.Registry.LocateAsync(Workload)).Should().Be(NotKnownYet);
        (await b.Registry.GetSessionAsync(Workload)).Should().BeNull();
        (await b.Registry.SendCommandAsync(Workload, Command)).Should().Be(WorkloadCommandDispatch.NoSession);
        cluster.CommandsAsked.Should().Be(0);
    }

    [Fact]
    public async Task A_session_opened_or_closed_while_the_grain_does_not_answer_is_told_again_every_five_seconds()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        cluster.Unreachable = new TimeoutException("The grain does not answer.");
        var session = await a.ConnectAsync(Workload);
        cluster.Time.Advance(WorkloadSessionRegistry.RetryDelay);
        cluster.Unreachable = null;
        (await b.Registry.LocateAsync(Workload)).Should().Be(Nowhere);

        cluster.Time.Advance(WorkloadSessionRegistry.RetryDelay);
        await Spin.UntilAsync(async () => await b.Registry.LocateAsync(Workload) == At("a"), Generous, "the grain was not told of the session");

        cluster.Unreachable = new TimeoutException("The grain does not answer.");
        await a.Registry.RemoveAsync(Workload, session.SessionId);
        cluster.Unreachable = null;
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await b.Registry.LocateAsync(Workload)).Should().Be(At("a"));

        cluster.Time.Advance(WorkloadSessionRegistry.RetryDelay);
        await Spin.UntilAsync(async () => await b.Registry.LocateAsync(Workload) == Nowhere, Generous, "the grain was not told of the end");
    }

    [Fact]
    public async Task The_sessions_of_a_replica_that_is_gone_are_nowhere_also_when_it_comes_back_under_its_name()
    {
        var (a, before) = (cluster.Join("a"), cluster.Join("b"));
        await before.ConnectAsync(Workload);

        cluster.Leave(before);

        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await a.Registry.GetAllAsync()).Should().BeEmpty();
        cluster.Time.Advance(TimeSpan.FromSeconds(1));
        cluster.Join("b");
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
    }

    [Fact]
    public async Task A_reconnect_on_another_replica_closes_the_older_session_as_superseded()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var older = await a.ConnectAsync(Workload);
        cluster.Time.Advance(TimeSpan.FromSeconds(5));

        var newer = await b.ConnectAsync(Workload);

        older.CloseCause.Should().Be(WorkloadSessionDisconnectCause.Superseded);
        newer.Closed.Should().BeFalse();
        (await a.Registry.LocateAsync(Workload)).Should().Be(At("b"));
        (await b.Registry.LocateAsync(Workload)).Should().Be(Here);
    }

    [Fact]
    public async Task A_session_told_after_a_newer_one_is_closed_on_its_own_replica()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        cluster.Unreachable = new TimeoutException("The grain does not answer.");
        var older = await b.ConnectAsync(Workload);
        cluster.Unreachable = null;
        cluster.Time.Advance(TimeSpan.FromSeconds(1));
        var newer = await a.ConnectAsync(Workload);

        cluster.Time.Advance(WorkloadSessionRegistry.RetryDelay);

        await Spin.UntilAsync(() => older.Closed, Generous, "the older session was not closed");
        older.CloseCause.Should().Be(WorkloadSessionDisconnectCause.Superseded);
        newer.Closed.Should().BeFalse();
        (await b.Registry.LocateAsync(Workload)).Should().Be(At("a"));
    }

    [Fact]
    public async Task Every_replica_reads_the_live_state_of_a_session_from_the_one_that_holds_it()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var own = await a.ConnectAsync(Guid.NewGuid());
        var session = await b.ConnectAsync(Workload);
        cluster.Time.Advance(TimeSpan.FromSeconds(10));
        session.HeardAt(cluster.Time.GetUtcNow());

        (await a.Registry.GetSessionAsync(Workload)).Should().Be(session.Info);
        (await a.Registry.GetAllAsync()).Should().BeEquivalentTo([own.Info, session.Info]);

        cluster.Reach = Reach.NoAnswer;
        (await a.Registry.GetSessionAsync(Workload)).Should().BeNull();
        (await a.Registry.LocateAsync(Workload)).Should().Be(At("b"));
        (await a.Registry.GetAllAsync()).Should().Equal(own.Info);
    }

    [Fact]
    public async Task A_command_for_a_session_on_another_replica_returns_the_adapters_answer()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var session = await b.ConnectAsync(Workload);
        var response = new AdapterCommandResponse(Command.CorrelationId, false, "busy", "The radio is busy.", """{"v":1}""", 12.5);

        var sending = a.Registry.SendCommandAndAwaitAsync(Workload, Command, TimeSpan.FromSeconds(20)).AsTask();
        session.Commands.Should().Equal(Command);
        sending.IsCompleted.Should().BeFalse();
        b.Awaiter.TryComplete(Workload, response).Should().BeTrue();

        var outcome = await sending;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response.Should().Be(response);
    }

    [Theory]
    [InlineData(true, WorkloadCommandDispatch.Delivered)]
    [InlineData(false, WorkloadCommandDispatch.SendFailed)]
    public async Task A_command_nobody_waits_for_ends_once_the_other_replica_wrote_it(bool writable, WorkloadCommandDispatch expected)
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var session = await b.ConnectAsync(Workload);
        session.Writable = writable;

        (await a.Registry.SendCommandAsync(Workload, Command)).Should().Be(expected);

        session.Commands.Should().Equal(Command);
        b.Awaiter.PendingCount.Should().Be(0);
    }

    [Theory]
    [InlineData(Reach.Gone, WorkloadCommandAwaitStatus.NoSession, WorkloadCommandDispatch.NoSession)]
    [InlineData(Reach.NoAnswer, WorkloadCommandAwaitStatus.Timeout, WorkloadCommandDispatch.SendFailed)]
    public async Task A_command_the_other_replica_did_not_answer_fails_and_is_never_sent_again(
        Reach reach, WorkloadCommandAwaitStatus awaited, WorkloadCommandDispatch notAwaited)
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        await b.ConnectAsync(Workload);
        cluster.Reach = reach;

        (await a.Registry.SendCommandAndAwaitAsync(Workload, Command, TimeSpan.FromSeconds(20))).Status.Should().Be(awaited);
        cluster.CommandsAsked.Should().Be(1);
        (await a.Registry.SendCommandAsync(Workload, Command)).Should().Be(notAwaited);
        cluster.CommandsAsked.Should().Be(2);
    }

    [Fact]
    public async Task A_command_for_a_session_the_other_replica_just_lost_ends_without_a_session()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var session = await b.ConnectAsync(Workload);
        cluster.Unreachable = new TimeoutException("The grain does not answer.");
        await b.Registry.RemoveAsync(Workload, session.SessionId);
        cluster.Unreachable = null;

        (await a.Registry.SendCommandAsync(Workload, Command)).Should().Be(WorkloadCommandDispatch.NoSession);
    }

    [Fact]
    public async Task A_caller_that_gives_up_a_command_on_another_replica_gets_no_session()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        await b.ConnectAsync(Workload);
        cluster.Reach = Reach.Silent;
        using var givingUp = new CancellationTokenSource();

        var sending = a.Registry.SendCommandAndAwaitAsync(Workload, Command, TimeSpan.FromSeconds(20), givingUp.Token).AsTask();
        await givingUp.CancelAsync();

        (await sending).Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
    }

    [Fact]
    public async Task A_local_wait_ends_with_the_answer_the_timeout_or_the_end_of_the_session()
    {
        var a = cluster.Join("a");
        var session = await a.ConnectAsync(Workload);
        Task<WorkloadCommandAwaitOutcome> Send() =>
            a.Registry.SendCommandAndAwaitAsync(Workload, Command, TimeSpan.FromSeconds(20)).AsTask();

        var answered = Send();
        a.Awaiter.TryComplete(Workload, new AdapterCommandResponse(Command.CorrelationId, Success: true));
        (await answered).Status.Should().Be(WorkloadCommandAwaitStatus.Completed);

        var unanswered = Send();
        cluster.Time.Advance(TimeSpan.FromSeconds(20));
        (await unanswered).Status.Should().Be(WorkloadCommandAwaitStatus.Timeout);

        var interrupted = Send();
        session.Drop();
        (await interrupted).Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
        a.Awaiter.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_reaches_only_a_session_this_replica_holds()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var session = await b.ConnectAsync(Workload);
        var frame = SessionProtocol.CreateHeartbeat();

        (await a.Registry.SendFrameAsync(Workload, frame)).Should().BeFalse();
        (await b.Registry.SendFrameAsync(Workload, frame)).Should().BeTrue();

        session.Frames.Should().Equal(frame);
    }

    [Fact]
    public async Task Terminating_closes_the_session_on_whichever_replica_holds_it()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var remote = await b.ConnectAsync(Workload);

        (await a.Registry.TerminateAsync(Workload, "token revoked")).Should().BeTrue();

        remote.CloseReason.Should().Be("token revoked");
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await a.Registry.TerminateAsync(Workload, "token revoked")).Should().BeFalse();
    }

    [Fact]
    public async Task Listeners_hear_of_each_local_session_once_when_it_opens_is_replaced_and_closes()
    {
        var a = cluster.Join("a");
        var heard = new List<(string Change, Guid SessionId)>();
        a.Registry.LocalSessionOpened += _ => throw new InvalidOperationException("listener");
        a.Registry.LocalSessionOpened += session => heard.Add(("opened", session.SessionId));
        a.Registry.LocalSessionClosed += session => heard.Add(("closed", session.SessionId));

        var first = await a.ConnectAsync(Workload);
        var second = await a.ConnectAsync(Workload);
        await a.Registry.RemoveAsync(Workload, first.SessionId);
        await a.Registry.TerminateAsync(Workload, "revoked");
        await a.Registry.RemoveAsync(Workload, second.SessionId);

        heard.Should().Equal(
            ("opened", first.SessionId), ("opened", second.SessionId), ("closed", first.SessionId), ("closed", second.SessionId));
        first.CloseCause.Should().Be(WorkloadSessionDisconnectCause.Superseded);
        (await a.Registry.GetSessionAsync(Workload)).Should().BeNull();
    }

    [Fact]
    public async Task A_session_registers_although_the_reconcile_request_fails()
    {
        var a = cluster.Join("a");
        a.Reconcile.NudgeInstanceAsync(default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("bus"));

        await a.ConnectAsync(Workload);

        (await a.Registry.LocateAsync(Workload)).Should().Be(Here);
    }

    [Fact]
    public async Task The_replica_that_opened_or_closed_a_session_asks_for_a_reconcile_of_its_workload()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));

        var session = await a.ConnectAsync(Workload);
        await a.Reconcile.Received(1).NudgeInstanceAsync(Workload, WorkloadReconcileReasons.Presence, Arg.Any<CancellationToken>());
        await a.Registry.RemoveAsync(Workload, session.SessionId);

        await a.Reconcile.Received(2).NudgeInstanceAsync(Workload, WorkloadReconcileReasons.Presence, Arg.Any<CancellationToken>());
        b.Reconcile.ReceivedCalls().Should().BeEmpty();
    }

    private static AdapterSessionLocation At(string replicaId) => new AdapterSessionLocation.At(replicaId);

    public enum Reach
    {
        Answers,
        Gone,
        NoAnswer,
        Fails,
        Silent,
    }

    private sealed class Replicas
    {
        private readonly List<Replica> joined = [];
        private readonly FakeBackendReplicas grainHome = new("grain-home");

        public Replicas() => Grains = new FakeAdapterSessionGrains(grainHome);

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 7, 5, 12, 0, 0, TimeSpan.Zero));

        public Reach Reach { get; set; }

        public FakeAdapterSessionGrains Grains { get; }

        public Exception? Unreachable
        {
            set => Grains.Unreachable = value;
        }

        public int CommandsAsked { get; set; }

        public Replica this[string replicaId] => joined.Single(replica => replica.Id == replicaId);

        public Replica Join(string replicaId)
        {
            var replica = new Replica(this, replicaId);
            joined.Add(replica);
            ShowMembers();
            replica.Changes.StartAsync(CancellationToken.None);
            return replica;
        }

        public void Leave(Replica replica)
        {
            joined.Remove(replica);
            replica.Changes.StopAsync(CancellationToken.None);
            ShowMembers();
        }

        private void ShowMembers()
        {
            grainHome.Active = [.. joined.Select(member => member.View.Self)];
            joined.ForEach(replica => replica.View.Active = grainHome.Active);
        }
    }

    private sealed class Replica
    {
        private readonly Replicas cluster;

        public Replica(Replicas cluster, string replicaId)
        {
            this.cluster = cluster;
            View = new FakeBackendReplicas(replicaId, cluster.Time.GetUtcNow());
            Registry = new WorkloadSessionRegistry(
                cluster.Grains,
                View,
                new PeerRequests(cluster),
                Awaiter,
                Options.Create(new WorkloadGatewayOptions()),
                cluster.Time,
                NullLogger<WorkloadSessionRegistry>.Instance);
            Requests = new AdapterSessionRequestHandler(Registry);
            Changes = new AdapterSessionReconcile(Registry, Reconcile, NullLogger<AdapterSessionReconcile>.Instance);
        }

        public string Id => View.Self.ReplicaId;

        public FakeBackendReplicas View { get; }

        public InProcessWorkloadCommandAwaiter Awaiter { get; } = new();

        public IWorkloadReconcileNudge Reconcile { get; } = Substitute.For<IWorkloadReconcileNudge>();

        public WorkloadSessionRegistry Registry { get; }

        public AdapterSessionRequestHandler Requests { get; }

        public AdapterSessionReconcile Changes { get; }

        public async Task<Session> ConnectAsync(Guid workloadId)
        {
            var session = new Session(workloadId, cluster.Time.GetUtcNow());
            await Registry.RegisterAsync(session);
            return session;
        }
    }

    private sealed class PeerRequests(Replicas cluster) : IReplicaRequests
    {
        public async Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
            string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
        {
            if (request is SendAdapterCommand)
            {
                cluster.CommandsAsked++;
            }

            switch (cluster.Reach)
            {
                case Reach.Gone:
                    return new ReplicaAnswer<TAnswer>.Gone();
                case Reach.NoAnswer:
                    return new ReplicaAnswer<TAnswer>.NoAnswer();
                case Reach.Fails:
                    throw new InvalidOperationException("The other replica failed.");
                case Reach.Silent:
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
            }

            var handler = (IReplicaRequestHandler<TRequest, TAnswer>)(object)cluster[replicaId].Requests;
            return new ReplicaAnswer<TAnswer>.Answered(Copy(await handler.HandleAsync(Copy(request), ct)));
        }

        private static T Copy<T>(T message) =>
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(message, ClusterBus.JsonOptions), ClusterBus.JsonOptions)!;
    }

    private sealed class Session(Guid workloadId, DateTimeOffset connectedAt) : IWorkloadSessionHandle
    {
        private readonly CancellationTokenSource closing = new();

        public Guid InstanceId { get; } = workloadId;

        public Guid SessionId => Info.SessionId;

        public WorkloadSessionInfo Info { get; private set; } = new(
            workloadId, Guid.NewGuid(), "spec-hash", new ProtocolRange("2", "1"), "1.0.0", "3", connectedAt, connectedAt, connectedAt.AddHours(1));

        public CancellationToken ClosingToken => closing.Token;

        public bool Writable { get; set; } = true;

        public List<AdapterCommand> Commands { get; } = [];

        public List<SessionEnvelope> Frames { get; } = [];

        public string? CloseReason { get; private set; }

        public WorkloadSessionDisconnectCause? CloseCause { get; private set; }

        public bool Closed => CloseReason is not null;

        public void Drop() => closing.Cancel();

        public void HeardAt(DateTimeOffset at) => Info = Info with { LastActivityUtc = at };

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return ValueTask.FromResult(Writable);
        }

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Frames.Add(envelope);
            return ValueTask.FromResult(Writable);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) => CloseAsync(reason, null, cancellationToken);

        public ValueTask CloseAsync(string reason, WorkloadSessionDisconnectCause? cause, CancellationToken cancellationToken)
        {
            (CloseReason, CloseCause) = (reason, cause);
            return ValueTask.CompletedTask;
        }
    }
}

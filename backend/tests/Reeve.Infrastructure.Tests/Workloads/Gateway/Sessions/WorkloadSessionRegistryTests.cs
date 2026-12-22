using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans.Serialization;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Tests.Cluster;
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
    public async Task A_replica_that_starts_learns_the_sessions_the_others_already_hold()
    {
        var a = cluster.Join("a");
        var session = await a.ConnectAsync(Workload);

        var b = cluster.Join("b");

        (await b.Registry.GetSessionAsync(Workload)).Should().Be(session.Info);
    }

    [Theory]
    [InlineData(Reach.Gone)]
    [InlineData(Reach.NoAnswer)]
    [InlineData(Reach.Fails)]
    public async Task A_replica_that_did_not_say_what_it_holds_leaves_the_session_not_known_until_its_next_list(Reach reach)
    {
        var a = cluster.Join("a");
        await a.ConnectAsync(Workload);
        cluster.Reach = reach;
        var b = cluster.Join("b");
        var other = Guid.NewGuid();

        (await b.Registry.LocateAsync(Workload)).Should().Be(NotKnownYet);
        (await b.Registry.LocateAsync(other)).Should().Be(NotKnownYet);
        (await b.Registry.SendCommandAsync(Workload, Command)).Should().Be(WorkloadCommandDispatch.NoSession);
        cluster.CommandsAsked.Should().Be(0);

        cluster.Time.Advance(AdapterSessionExchange.PublishInterval);

        (await b.Registry.LocateAsync(Workload)).Should().Be(At("a"));
        (await b.Registry.LocateAsync(other)).Should().Be(Nowhere);
    }

    [Fact]
    public async Task A_read_waits_two_seconds_for_an_open_question_and_then_says_that_it_does_not_know()
    {
        cluster.Join("a");
        cluster.Reach = Reach.Silent;
        var b = cluster.Join("b");

        var read = b.Registry.LocateAsync(Workload).AsTask();
        cluster.Time.Advance(TimeSpan.FromSeconds(1.9));
        read.IsCompleted.Should().BeFalse();
        cluster.Time.Advance(TimeSpan.FromSeconds(0.1));

        (await read).Should().Be(NotKnownYet);
    }

    [Fact]
    public async Task A_read_that_waits_for_an_open_question_goes_on_with_the_answer()
    {
        var a = cluster.Join("a");
        cluster.Reach = Reach.Silent;
        var b = cluster.Join("b");
        var read = b.Registry.LocateAsync(Workload).AsTask();
        read.IsCompleted.Should().BeFalse();

        await a.ConnectAsync(Workload);

        (await read).Should().Be(At("a"));
    }

    [Fact]
    public async Task The_sessions_of_a_replica_that_is_gone_disappear_and_its_late_list_changes_nothing()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        await b.ConnectAsync(Workload);
        var late = b.Registry.ListLocal();

        cluster.Leave(b);

        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        await a.Bus.Local.DeliverAsync(ClusterChannels.GatewaySessionLists, late);
        (await a.Registry.LocateAsync(Workload)).Should().Be(Nowhere);
        (await a.Registry.GetAllAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_came_back_under_its_name_does_not_inherit_the_sessions_of_the_process_before()
    {
        var (a, before) = (cluster.Join("a"), cluster.Join("b"));
        await before.ConnectAsync(Workload);
        var late = before.Registry.ListLocal();
        cluster.Leave(before);
        cluster.Time.Advance(TimeSpan.FromSeconds(1));
        cluster.Reach = Reach.NoAnswer;

        cluster.Join("b");
        await a.Bus.Local.DeliverAsync(ClusterChannels.GatewaySessionLists, late);

        (await a.Registry.LocateAsync(Workload)).Should().Be(NotKnownYet);
    }

    [Fact]
    public async Task A_list_that_was_overtaken_by_a_newer_one_is_ignored()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var overtaken = b.Registry.ListLocal();
        await b.ConnectAsync(Workload);

        await a.Bus.Local.DeliverAsync(ClusterChannels.GatewaySessionLists, overtaken);

        (await a.Registry.LocateAsync(Workload)).Should().Be(At("b"));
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
    public async Task An_older_session_announced_late_does_not_close_the_newer_one()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        cluster.BusLosesMessages = true;
        var older = await b.ConnectAsync(Workload);
        var late = b.Registry.ListLocal(older.SessionId);
        cluster.BusLosesMessages = false;
        cluster.Time.Advance(TimeSpan.FromSeconds(5));
        var newer = await a.ConnectAsync(Workload);

        await a.Bus.Local.DeliverAsync(ClusterChannels.GatewaySessionLists, late);

        newer.Closed.Should().BeFalse();
        (await a.Registry.LocateAsync(Workload)).Should().Be(Here);
    }

    [Fact]
    public async Task A_lost_message_is_repaired_by_the_periodic_list_which_closes_nothing()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var older = await a.ConnectAsync(Workload);
        cluster.Time.Advance(TimeSpan.FromSeconds(5));
        cluster.BusLosesMessages = true;
        var newer = await b.ConnectAsync(Workload);
        (await a.Registry.LocateAsync(Workload)).Should().Be(Here);
        cluster.BusLosesMessages = false;

        cluster.Time.Advance(AdapterSessionExchange.PublishInterval);

        (await a.Registry.LocateAsync(Workload)).Should().Be(At("b"));
        (await b.Registry.LocateAsync(Workload)).Should().Be(Here);
        (await a.Registry.GetAllAsync()).Should().Equal(newer.Info);
        older.Closed.Should().BeFalse();
        newer.Closed.Should().BeFalse();
    }

    [Fact]
    public async Task The_last_activity_is_live_on_the_holding_replica_and_from_the_last_list_on_the_others()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        var session = await b.ConnectAsync(Workload);
        var connectedAt = cluster.Time.GetUtcNow();
        cluster.Time.Advance(TimeSpan.FromSeconds(10));
        session.HeardAt(cluster.Time.GetUtcNow());

        (await b.Registry.GetSessionAsync(Workload))!.LastActivityUtc.Should().Be(connectedAt.AddSeconds(10));
        (await a.Registry.GetSessionAsync(Workload))!.LastActivityUtc.Should().Be(connectedAt);

        cluster.Time.Advance(AdapterSessionExchange.PublishInterval);

        (await a.Registry.GetSessionAsync(Workload))!.LastActivityUtc.Should().Be(connectedAt.AddSeconds(10));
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
        cluster.BusLosesMessages = true;
        await b.Registry.RemoveAsync(Workload, session.SessionId);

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
    public async Task Terminating_reaches_a_session_whose_list_was_lost()
    {
        var (a, b) = (cluster.Join("a"), cluster.Join("b"));
        cluster.BusLosesMessages = true;
        var remote = await b.ConnectAsync(Workload);
        cluster.BusLosesMessages = false;

        await a.Registry.TerminateAsync(Workload, "token revoked");

        remote.Closed.Should().BeTrue();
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
    public async Task A_session_registers_although_the_bus_never_answers_and_the_reconcile_request_fails()
    {
        var a = cluster.Join("a");
        cluster.Join("b");
        cluster.BusHangs = true;
        a.Reconcile.NudgeInstanceAsync(default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("bus"));

        var registering = a.ConnectAsync(Workload);

        registering.IsCompletedSuccessfully.Should().BeTrue();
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

    [Fact]
    public void The_text_of_a_command_and_its_answer_shows_no_payload()
    {
        var answer = AdapterCommandAnswer.From(WorkloadCommandAwaitOutcome.Completed(
            new AdapterCommandResponse(Command.CorrelationId, false, "refused", "code 4711 is wrong", """{"secret":"4711"}""")));

        SendAdapterCommand.From(Workload, Command, null).ToString().Should().NotContain("4711").And.Contain(Command.CommandKind);
        answer.ToString().Should().NotContain("4711");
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

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 7, 5, 12, 0, 0, TimeSpan.Zero));

        public Serializer Serializer { get; } =
            new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<Serializer>();

        public Reach Reach { get; set; }

        public bool BusLosesMessages { get; set; }

        public bool BusHangs { get; set; }

        public int CommandsAsked { get; set; }

        public Replica this[string replicaId] => joined.Single(replica => replica.Id == replicaId);

        public IEnumerable<Replica> OthersThan(string replicaId) => joined.Where(replica => replica.Id != replicaId).ToArray();

        public Replica Join(string replicaId)
        {
            var replica = new Replica(this, replicaId);
            joined.Add(replica);
            ShowMembers();
            replica.Exchange.StartAsync(CancellationToken.None);
            return replica;
        }

        public void Leave(Replica replica)
        {
            joined.Remove(replica);
            replica.Exchange.StopAsync(CancellationToken.None);
            ShowMembers();
        }

        private void ShowMembers() => joined.ForEach(replica => replica.View.Active = [.. joined.Select(member => member.View.Self)]);
    }

    private sealed class Replica
    {
        private readonly Replicas cluster;

        public Replica(Replicas cluster, string replicaId)
        {
            this.cluster = cluster;
            View = new FakeBackendReplicas(replicaId, cluster.Time.GetUtcNow());
            Bus = new PeerBus(cluster, replicaId);
            var requests = new PeerRequests(cluster);
            Registry = new WorkloadSessionRegistry(
                View, requests, Bus, Awaiter, Options.Create(new WorkloadGatewayOptions()), cluster.Time, NullLogger<WorkloadSessionRegistry>.Instance);
            Exchange = new AdapterSessionExchange(
                Registry, View, requests, Bus, Reconcile, cluster.Time, NullLogger<AdapterSessionExchange>.Instance);
        }

        public string Id => View.Self.ReplicaId;

        public FakeBackendReplicas View { get; }

        public PeerBus Bus { get; }

        public InProcessWorkloadCommandAwaiter Awaiter { get; } = new();

        public IWorkloadReconcileNudge Reconcile { get; } = Substitute.For<IWorkloadReconcileNudge>();

        public WorkloadSessionRegistry Registry { get; }

        public AdapterSessionExchange Exchange { get; }

        public async Task<Session> ConnectAsync(Guid workloadId)
        {
            var session = new Session(workloadId, cluster.Time.GetUtcNow());
            await Registry.RegisterAsync(session);
            return session;
        }
    }

    private sealed class PeerBus(Replicas cluster, string replicaId) : IClusterBus
    {
        public FakeClusterBus Local { get; } = new();

        public async Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            if (cluster.BusHangs)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (cluster.BusLosesMessages)
            {
                return;
            }

            var message = JsonSerializer.SerializeToUtf8Bytes(payload, ClusterBus.JsonOptions);
            foreach (var other in cluster.OthersThan(replicaId))
            {
                await other.Bus.Local.DeliverAsync(channel, JsonSerializer.Deserialize<T>(message, ClusterBus.JsonOptions));
            }
        }

        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IDisposable Subscribe<T>(
            string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) =>
            Local.Subscribe(channel, handler, onReconcile);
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

            var handler = (IReplicaRequestHandler<TRequest, TAnswer>)(object)cluster[replicaId].Exchange;
            return new ReplicaAnswer<TAnswer>.Answered(Copy(await handler.HandleAsync(Copy(request), ct)));
        }

        private T Copy<T>(T message) => cluster.Serializer.Deserialize<T>(cluster.Serializer.SerializeToArray(message));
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

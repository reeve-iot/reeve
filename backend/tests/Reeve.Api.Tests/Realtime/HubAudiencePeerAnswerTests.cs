using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Api.Realtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Realtime;

public sealed class HubAudiencePeerAnswerTests : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly ReplicaInfo Peer = new("b", "test", "127.0.0.2", DateTimeOffset.UnixEpoch);
    private static readonly ReplicaProcess Sender = ReplicaProcess.Of(Peer);

    private readonly FakeBackendReplicas replicas = new("a");
    private readonly ScriptedPeer peer = new();
    private readonly SignalingClock clock = new();
    private readonly CapturedLogs logs = new();
    private readonly LoggerFactory loggers;
    private readonly HubAudience<RoomHub> audience;

    public HubAudiencePeerAnswerTests()
    {
        replicas.Active = [replicas.Self, Peer];
        loggers = new LoggerFactory([logs]);
        audience = new HubAudience<RoomHub>(peer, replicas, clock, new Logger<HubAudience<RoomHub>>(loggers));
    }

    public void Dispose() => loggers.Dispose();

    [Fact]
    public async Task A_peer_that_is_gone_when_asked_to_stop_is_not_told_of_the_next_client()
    {
        peer.Answers = _ => Task.FromResult<ReplicaAnswer<HubAudienceHeard>>(new ReplicaAnswer<HubAudienceHeard>.Gone());

        audience.RelayedBy(Sender);
        await audience.ArriveAsync();

        peer.Asked.Should().ContainSingle().Which.HasClients.Should().BeFalse();
    }

    [Fact]
    public void A_stop_that_throws_is_reported_and_asked_again_with_the_next_relay()
    {
        peer.Answers = _ => throw new InvalidOperationException("the link broke");
        audience.RelayedBy(Sender);
        peer.Answers = Heard;

        audience.RelayedBy(Sender);
        audience.RelayedBy(Sender);

        peer.Asked.Should().HaveCount(2).And.OnlyContain(asked => !asked.HasClients);
        logs.Entries.Should().ContainSingle().Which.Message.Should().Contain("the replica b could not be told");
    }

    [Fact]
    public async Task A_client_connects_although_telling_the_peer_throws_and_the_failure_is_reported()
    {
        audience.RelayedBy(Sender);
        peer.Answers = _ => throw new InvalidOperationException("the link broke");

        await audience.ArriveAsync();

        logs.Entries.Should().ContainSingle().Which.Message.Should().Contain("the replica b could not be told");
    }

    [Fact]
    public async Task An_answer_to_a_stop_that_a_client_has_overtaken_does_not_mark_the_peer_quiet()
    {
        var stopAnswer = new TaskCompletionSource<ReplicaAnswer<HubAudienceHeard>>();
        peer.Answers = change => change.HasClients
            ? Task.FromResult<ReplicaAnswer<HubAudienceHeard>>(new ReplicaAnswer<HubAudienceHeard>.NoAnswer())
            : stopAnswer.Task;
        audience.RelayedBy(Sender);
        var arrival = audience.ArriveAsync();
        await clock.TimerStartedAsync(RetryDelay);
        audience.Leave();

        await Task.Run(
            () => stopAnswer.SetResult(new ReplicaAnswer<HubAudienceHeard>.Answered(new HubAudienceHeard())),
            TestContext.Current.CancellationToken);
        audience.RelayedBy(Sender);

        peer.Asked.Count(asked => !asked.HasClients).Should().Be(2);
        clock.Advance(RetryDelay);
        await arrival;
    }

    [Fact]
    public async Task Disposal_ends_the_telling_of_a_silent_peer_without_a_warning_or_another_try()
    {
        audience.RelayedBy(Sender);
        peer.Answers = _ => Task.FromResult<ReplicaAnswer<HubAudienceHeard>>(new ReplicaAnswer<HubAudienceHeard>.NoAnswer());
        var arrival = audience.ArriveAsync();
        await clock.TimerStartedAsync(RetryDelay);

        audience.Dispose();
        await arrival;

        peer.Asked.Count(asked => asked.HasClients).Should().Be(1);
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Disposal_cuts_off_a_stop_in_flight_without_a_warning()
    {
        var cut = new TaskCompletionSource<ReplicaAnswer<HubAudienceHeard>>();
        peer.Answers = _ => cut.Task;
        audience.RelayedBy(Sender);

        audience.Dispose();

        peer.LastToken.IsCancellationRequested.Should().BeTrue();
        await Task.Run(
            () => cut.SetException(new OperationCanceledException(peer.LastToken)), TestContext.Current.CancellationToken);
        logs.Entries.Should().BeEmpty();
    }

    private static Task<ReplicaAnswer<HubAudienceHeard>> Heard(HubAudienceChanged change) =>
        Task.FromResult<ReplicaAnswer<HubAudienceHeard>>(
            new ReplicaAnswer<HubAudienceHeard>.Answered(new HubAudienceHeard()));

    private sealed class ScriptedPeer : IReplicaRequests
    {
        private readonly ConcurrentQueue<HubAudienceChanged> asked = new();

        public IReadOnlyCollection<HubAudienceChanged> Asked => asked;

        public CancellationToken LastToken { get; private set; }

        public Func<HubAudienceChanged, Task<ReplicaAnswer<HubAudienceHeard>>> Answers { get; set; } = Heard;

        public Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
            string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
        {
            var change = (HubAudienceChanged)(object)request!;
            LastToken = ct;
            asked.Enqueue(change);
            return (Task<ReplicaAnswer<TAnswer>>)(object)Answers(change);
        }
    }
}

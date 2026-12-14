using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolCallbackSessionsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SendOverhead = TimeSpan.FromSeconds(4);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly ReplicaEligibility eligibility = new();
    private readonly FakeTimeProvider time = new();
    private readonly Guid process = Guid.NewGuid();
    private readonly Guid hostProcess = Guid.NewGuid();
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly PoolCallbackSessions sessions;

    public PoolCallbackSessionsTests()
    {
        relay.Local.Returns(new ReplicaProcess("forwarder", process));
        relay.SendOverhead.Returns(SendOverhead);
        sessions = new PoolCallbackSessions(relay, eligibility, time, NullLogger<PoolCallbackSessions>.Instance);
    }

    private sealed class FakeReceiver : IPoolCallbackReceiver
    {
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Received { get; } = [];

        public TaskCompletionSource? Hold { get; init; }

        public Exception? Throws { get; init; }

        public string? Answer { get; init; }

        public int Ends { get; private set; }

        public TaskCompletionSource? EndHold { get; init; }

        private readonly TaskCompletionSource endFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool EndTokenCancelled { get; private set; }

        public Task EndFinished => endFinished.Task;

        public Task EndedTask => ended.Task;

        public Task Entered => entered.Task;

        public async Task<string?> ReceiveAsync(JsonElement body, CancellationToken cancellationToken)
        {
            Received.Add(body.GetRawText());
            entered.TrySetResult();
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return Throws is null ? Answer : throw Throws;
        }

        public async Task EndAsync(CancellationToken cancellationToken)
        {
            Ends++;
            ended.TrySetResult();
            if (EndHold is { } hold)
            {
                await hold.Task;
                EndTokenCancelled = cancellationToken.IsCancellationRequested;
            }

            endFinished.TrySetResult();
        }
    }

    private FakeReceiver Held(FakeReceiver? receiver = null, string pool = "garage")
    {
        receiver ??= new FakeReceiver();
        sessions.Hold(sessionId, hostProcess, pool, receiver);
        return receiver;
    }

    private string Callback(long sequence, string body = "{}", string? build = null, Guid? target = null, Guid? session = null) =>
        PoolCallbackWire.WriteRequest(new PoolCallbackRequest(
            build ?? PoolBuild.Current, target ?? process, session ?? sessionId, sequence, PoolForwardRig.Json(body)));

    private async Task<PoolCallbackAnswer> HandleAsync(string payload, CancellationToken cancellationToken = default) =>
        PoolCallbackWire.ReadAnswer(await sessions.HandleAsync(payload, cancellationToken));

    [Fact]
    public async Task A_callback_of_another_build_is_answered_build_mismatch_before_the_fence_and_the_session_are_looked_at()
    {
        eligibility.Fence();

        (await HandleAsync(Callback(1, build: "another-build"))).Status.Should().Be(PoolCallbackStatus.BuildMismatch);
    }

    [Fact]
    public async Task A_fenced_forwarder_answers_fenced_and_delivers_nothing()
    {
        var receiver = Held();
        eligibility.Fence();

        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.Fenced);
        receiver.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fenced_forwarder_ends_the_session_it_holds_so_the_viewer_is_told()
    {
        var receiver = Held();
        eligibility.Fence();

        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.Fenced);
        await receiver.EndedTask.WaitAsync(Guard);

        receiver.Ends.Should().Be(1);
    }

    [Fact]
    public async Task A_fenced_answer_to_a_callback_for_another_process_ends_nothing()
    {
        var receiver = Held();
        eligibility.Fence();

        (await HandleAsync(Callback(1, target: Guid.NewGuid()))).Status.Should().Be(PoolCallbackStatus.Fenced);

        receiver.Ends.Should().Be(0);
    }

    [Fact]
    public async Task The_end_after_a_late_delivery_is_not_bound_by_the_delivery_bound_that_has_passed()
    {
        var gate = new TaskCompletionSource();
        var endHold = new TaskCompletionSource();
        var receiver = Held(new FakeReceiver { Hold = gate, EndHold = endHold });
        var bound = PoolCallbackBudget.DeliveryBound(SendOverhead);

        var pending = HandleAsync(Callback(1));
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(bound);
        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Late);
        await receiver.EndedTask.WaitAsync(Guard);
        time.Advance(bound);
        endHold.SetResult();
        await receiver.EndFinished.WaitAsync(Guard);

        receiver.EndTokenCancelled.Should().BeFalse();
    }

    [Fact]
    public void A_relay_overhead_that_leaves_no_delivery_bound_is_refused_at_construction_with_a_plain_text()
    {
        relay.SendOverhead.Returns(PoolCallbackBudget.CallbackAnswerBudget);

        var build = () => new PoolCallbackSessions(relay, eligibility, time, NullLogger<PoolCallbackSessions>.Instance);

        build.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("callback");
    }

    [Fact]
    public async Task A_callback_for_a_session_this_process_does_not_hold_is_answered_unknown_session()
    {
        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_callback_addressed_to_another_process_is_answered_unknown_session_and_delivers_nothing()
    {
        var receiver = Held();

        (await HandleAsync(Callback(1, target: Guid.NewGuid()))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
        receiver.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_payload_that_does_not_read_is_answered_unreadable()
    {
        (await HandleAsync("{\"build\":1}")).Status.Should().Be(PoolCallbackStatus.Unreadable);
    }

    [Fact]
    public async Task Callbacks_are_delivered_in_sequence_and_the_answer_carries_the_body_the_receiver_returns()
    {
        var receiver = Held(new FakeReceiver { Answer = "revealed" });

        var first = await HandleAsync(Callback(1, "{\"n\":1}"));
        var second = await HandleAsync(Callback(2, "{\"n\":2}"));

        (first.Status, first.Body).Should().Be((PoolCallbackStatus.Ok, "revealed"));
        second.Status.Should().Be(PoolCallbackStatus.Ok);
        receiver.Received.Should().Equal("{\"n\":1}", "{\"n\":2}");
        receiver.Ends.Should().Be(0);
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(1, 1)]
    [InlineData(0, 2)]
    public async Task A_sequence_that_is_not_the_next_one_ends_the_session_and_later_callbacks_are_unknown(int delivered, long next)
    {
        var receiver = Held();
        for (var sequence = 1; sequence <= delivered; sequence++)
        {
            (await HandleAsync(Callback(sequence))).Status.Should().Be(PoolCallbackStatus.Ok);
        }

        (await HandleAsync(Callback(next))).Status.Should().Be(PoolCallbackStatus.OutOfOrder);
        await receiver.EndedTask.WaitAsync(Guard);

        receiver.Ends.Should().Be(1);
        receiver.Received.Should().HaveCount(delivered);
        (await HandleAsync(Callback(delivered + 1))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_delivery_that_is_not_made_within_the_callback_budget_less_the_relay_overhead_ends_the_session()
    {
        var gate = new TaskCompletionSource();
        var receiver = Held(new FakeReceiver { Hold = gate });
        var bound = PoolCallbackBudget.CallbackAnswerBudget - SendOverhead;

        var pending = HandleAsync(Callback(1));
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(bound - TimeSpan.FromMilliseconds(1));
        pending.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));

        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Late);
        await receiver.EndedTask.WaitAsync(Guard);
        receiver.Ends.Should().Be(1);
        (await HandleAsync(Callback(2))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_receiver_that_throws_ends_the_session_and_the_answer_says_failed()
    {
        var receiver = Held(new FakeReceiver { Throws = new InvalidOperationException("the viewer failed") });

        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.Failed);
        await receiver.EndedTask.WaitAsync(Guard);

        receiver.Ends.Should().Be(1);
        (await HandleAsync(Callback(2))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_cancelled_ask_is_not_an_end_of_the_session()
    {
        var gate = new TaskCompletionSource();
        var receiver = Held(new FakeReceiver { Hold = gate });
        using var cancellation = new CancellationTokenSource();

        var pending = sessions.HandleAsync(Callback(1), cancellation.Token);
        await receiver.Entered.WaitAsync(Guard);
        await cancellation.CancelAsync();

        await pending.Awaiting(p => p.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
        receiver.Ends.Should().Be(0);
    }

    [Fact]
    public async Task An_ended_session_is_released_and_a_released_session_gets_no_end_call()
    {
        var receiver = Held();

        sessions.Release(sessionId).Should().BeTrue();

        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
        receiver.Ends.Should().Be(0);
        sessions.Release(sessionId).Should().BeFalse();
    }

    [Fact]
    public async Task A_refresh_ends_the_sessions_whose_host_process_the_cache_no_longer_names_for_their_pool()
    {
        var other = Guid.NewGuid();
        var otherSession = Guid.NewGuid();
        var stays = new FakeReceiver();
        var movedHost = Held(pool: "garage");
        var gone = new FakeReceiver();
        sessions.Hold(otherSession, hostProcess, "cellar", gone);
        var keptSession = Guid.NewGuid();
        sessions.Hold(keptSession, other, "attic", stays);

        sessions.OnRefreshed(new RemoteRefresh(
            new HashSet<Guid> { other },
            new Dictionary<string, Guid> { ["garage"] = other, ["attic"] = other }));
        await movedHost.EndedTask.WaitAsync(Guard);
        await gone.EndedTask.WaitAsync(Guard);

        stays.Ends.Should().Be(0);
        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
        (await HandleAsync(Callback(1, session: keptSession))).Status.Should().Be(PoolCallbackStatus.Ok);
        (await HandleAsync(Callback(1, session: otherSession))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_refresh_that_still_names_the_host_process_ends_nothing()
    {
        var receiver = Held();

        sessions.OnRefreshed(new RemoteRefresh(new HashSet<Guid> { hostProcess }, new Dictionary<string, Guid> { ["garage"] = hostProcess }));

        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.Ok);
        receiver.Ends.Should().Be(0);
    }

    [Fact]
    public async Task Ending_a_session_by_its_id_removes_it_and_tells_the_receiver_once()
    {
        var receiver = Held();

        sessions.End(sessionId);
        sessions.End(sessionId);
        await receiver.EndedTask.WaitAsync(Guard);

        receiver.Ends.Should().Be(1);
        (await HandleAsync(Callback(1))).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }
}

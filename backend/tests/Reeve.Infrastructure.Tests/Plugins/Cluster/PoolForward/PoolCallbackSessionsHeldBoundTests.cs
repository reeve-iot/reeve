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

public sealed class PoolCallbackSessionsHeldBoundTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SendOverhead = TimeSpan.FromSeconds(4);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly FakeTimeProvider time = new();
    private readonly Guid process = Guid.NewGuid();
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly PoolCallbackSessions sessions;

    public PoolCallbackSessionsHeldBoundTests()
    {
        relay.Local.Returns(new ReplicaProcess("forwarder", process));
        relay.SendOverhead.Returns(SendOverhead);
        relay.MaxPayloadBytes.Returns(1024 * 1024);
        sessions = new PoolCallbackSessions(relay, new ReplicaEligibility(), time, NullLogger<PoolCallbackSessions>.Instance);
    }

    private sealed class SlowReceiver : IPoolCallbackReceiver
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task;

        public async Task<string?> ReceiveAsync(JsonElement body, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken);
            return "done";
        }

        public Task EndAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private async Task<PoolCallbackAnswer> HandleAsync(long sequence = 1) =>
        PoolCallbackWire.ReadAnswer(await sessions.HandleAsync(
            PoolCallbackWire.WriteRequest(new PoolCallbackRequest(PoolBuild.Current, process, sessionId, sequence, PoolForwardRig.Json("{}"))), CancellationToken.None));

    [Fact]
    public async Task A_session_held_with_a_longer_bound_takes_a_delivery_that_a_viewer_session_would_end_late()
    {
        var receiver = new SlowReceiver();
        var viewerBound = PoolCallbackBudget.DeliveryBound(SendOverhead);
        sessions.Hold(sessionId, Guid.NewGuid(), "garage", receiver, PoolCallbackBudget.RevealCallbackBudget);

        var pending = HandleAsync();
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(viewerBound + TimeSpan.FromSeconds(1));
        pending.IsCompleted.Should().BeFalse();
        receiver.Gate.SetResult();

        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Ok);
    }

    [Fact]
    public async Task A_session_held_with_a_bound_ends_late_when_its_own_bound_is_spent()
    {
        var receiver = new SlowReceiver();
        sessions.Hold(sessionId, Guid.NewGuid(), "garage", receiver, PoolCallbackBudget.RevealCallbackBudget);

        var pending = HandleAsync();
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(PoolCallbackBudget.RevealCallbackBudget);

        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Late);
        (await HandleAsync(2)).Status.Should().Be(PoolCallbackStatus.UnknownSession);
    }

    [Fact]
    public async Task A_session_held_without_a_bound_keeps_the_bound_of_a_viewer_session()
    {
        var receiver = new SlowReceiver();
        sessions.Hold(sessionId, Guid.NewGuid(), "garage", receiver);

        var pending = HandleAsync();
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(PoolCallbackBudget.DeliveryBound(SendOverhead));

        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Late);
    }

    [Fact]
    public void An_answer_fits_while_the_relay_can_carry_it_and_not_when_it_cannot()
    {
        relay.AnswerSize(Arg.Any<string>()).Returns(call => call.ArgAt<string>(0).Length);

        sessions.AnswerFits("short").Should().BeTrue();

        relay.MaxPayloadBytes.Returns(20);
        sessions.AnswerFits("short").Should().BeFalse();
    }
}

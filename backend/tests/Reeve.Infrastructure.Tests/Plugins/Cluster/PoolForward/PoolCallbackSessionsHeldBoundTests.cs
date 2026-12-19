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
    public async Task A_held_session_ends_late_when_the_delivery_bound_of_a_callback_is_spent()
    {
        var receiver = new SlowReceiver();
        sessions.Hold(sessionId, Guid.NewGuid(), "garage", receiver);

        var pending = HandleAsync();
        await receiver.Entered.WaitAsync(Guard);
        time.Advance(PoolCallbackBudget.DeliveryBound(SendOverhead));

        (await pending.WaitAsync(Guard)).Status.Should().Be(PoolCallbackStatus.Late);
    }
}

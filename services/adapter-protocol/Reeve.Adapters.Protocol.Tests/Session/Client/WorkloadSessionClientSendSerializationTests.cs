using System.Net.WebSockets;
using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientSendSerializationTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    private static WorkloadSessionOptions OptionsFor() => new()
    {
        GatewayUrl = new Uri($"ws://in-memory/ws/workloads/{Instance}"),
        WorkloadToken = "rwt_test-token",
        InstanceId = Instance.ToString(),
        AppVersion = "2.1.2",
        SpecHash = "sha256:deadbeef",
        Protocol = new ProtocolRange("1", "1")
    };

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    [Fact]
    public async Task Client_HoldsSecondSendOutOfTheTransport_WhileTheFirstIsInFlight()
    {
        var transport = new GatedTransport();
        var factory = new SingleTransportFactory(transport);
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(
            OptionsFor(), factory, owner, delay: NoDelay, heartbeatDelay: (_, ct) => Task.Delay(Timeout.Infinite, ct));

        using var cts = new CancellationTokenSource();
        transport.QueueHandshakeAck();
        var run = Task.Run(() => client.RunAsync(cts.Token));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await AsyncWait.UntilAsync(() => transport.SendCount >= 2, "HELLO + snapshot were sent");
            await transport.ReceiveLoopParked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            transport.HoldSendsUntil(gate.Task);

            client.PublishAsync(new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = 1 }));
            await transport.FirstHeldSend.Task.WaitAsync(TimeSpan.FromSeconds(10));

            transport.DeliverInbound(SessionProtocol.CreateHeartbeat());

            transport.OverlapThrew.Should().BeFalse("a serialized client never triggers the ClientWebSocket overlap guard");
            transport.MaxConcurrentSends.Should().Be(1, "the second send must wait while the first is in the transport");
            transport.EnteredHeldSends.Should().Be(1);

            gate.SetResult();
            await transport.BothSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

            transport.SentAfterHold.Should().Equal(SessionFrameType.Data, SessionFrameType.Heartbeat);
            transport.MaxConcurrentSends.Should().Be(1);
        }
        finally
        {
            gate.TrySetResult();
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class GatedTransport : IWorkloadClientTransport
    {
        private readonly ConcurrentQueue<byte[]> handshake = new();
        private readonly ConcurrentQueue<SessionFrameType> sentAfterHold = new();
        private TaskCompletionSource<byte[]?> nextInbound = NewInboundSlot();
        private Task? gate;
        private int concurrentSends;
        private int maxConcurrentSends;
        private int sendCount;
        private int enteredHeldSends;
        private volatile bool overlapThrew;

        public TaskCompletionSource ReceiveLoopParked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstHeldSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BothSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SendCount => Volatile.Read(ref sendCount);
        public int MaxConcurrentSends => Volatile.Read(ref maxConcurrentSends);
        public int EnteredHeldSends => Volatile.Read(ref enteredHeldSends);
        public bool OverlapThrew => overlapThrew;
        public IReadOnlyCollection<SessionFrameType> SentAfterHold => sentAfterHold.ToArray();

        public void QueueHandshakeAck() =>
            handshake.Enqueue(SessionProtocol.SerializeToUtf8Bytes(
                SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString()))));

        public void HoldSendsUntil(Task release) => Volatile.Write(ref gate, release);

        public void DeliverInbound(SessionEnvelope envelope) =>
            Interlocked.Exchange(ref nextInbound, NewInboundSlot())
                .SetResult(SessionProtocol.SerializeToUtf8Bytes(envelope));

        private static TaskCompletionSource<byte[]?> NewInboundSlot() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref concurrentSends);
            InterlockedMax(ref maxConcurrentSends, now);
            if (now > 1)
            {
                overlapThrew = true;
                Interlocked.Decrement(ref concurrentSends);
                throw new InvalidOperationException(
                    "There is already one outstanding 'SendAsync' call for this WebSocket instance.");
            }

            try
            {
                var held = Volatile.Read(ref gate);
                if (held is null)
                {
                    Interlocked.Increment(ref sendCount);
                    return;
                }

                Interlocked.Increment(ref enteredHeldSends);
                FirstHeldSend.TrySetResult();
                await held;
                sentAfterHold.Enqueue(SessionProtocol.Parse(utf8Frame.ToArray()).Envelope!.Type);
                if (sentAfterHold.Count >= 2)
                {
                    BothSent.TrySetResult();
                }
            }
            finally
            {
                Interlocked.Decrement(ref concurrentSends);
            }
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (handshake.TryDequeue(out var frame))
            {
                return frame;
            }

            var pending = Volatile.Read(ref nextInbound);
            using var registration = cancellationToken.Register(() => pending.TrySetResult(null));
            ReceiveLoopParked.TrySetResult();
            return await pending.Task;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class SingleTransportFactory(IWorkloadClientTransport transport) : IWorkloadClientTransportFactory
    {
        private int handedOut;

        public IWorkloadClientTransport Create() =>
            Interlocked.Increment(ref handedOut) == 1
                ? transport
                : new NullTransport();
    }

    private sealed class NullTransport : IWorkloadClientTransport
    {
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

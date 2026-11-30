using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientOutboundDrainTests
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
    public async Task Client_DoesNotReplayPreDisconnectData_AfterReconnectSnapshot()
    {
        var factory = new ScriptedTransportFactory();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), factory, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        var session0 = await factory.NextConnectionAsync();
        session0.QueueHelloAck(new ProtocolRange("1", "1"));
        await AsyncWait.UntilAsync(() => session0.HasSnapshot, "session 0 handshake + snapshot complete");

        session0.PauseSends();
        client.PublishAsync(new DeviceStateMessage("dev-STALE-1", new Dictionary<string, object> { ["v"] = 1 }));
        client.PublishAsync(new DeviceStateMessage("dev-STALE-2", new Dictionary<string, object> { ["v"] = 2 }));
        await AsyncWait.UntilAsync(() => session0.SendAttemptsAfterPause >= 1, "the stale DATA reached the (gated) pump");

        session0.Disconnect();

        var session1 = await factory.NextConnectionAsync();
        session1.QueueHelloAck(new ProtocolRange("1", "1"));
        await AsyncWait.UntilAsync(() => session1.HasSnapshot, "session 1 re-snapshots on reconnect");

        client.PublishAsync(new DeviceStateMessage("dev-FRESH", new Dictionary<string, object> { ["v"] = 2 }));
        await AsyncWait.UntilAsync(
            () => session1.Sent.Any(f => f.Type == SessionFrameType.Data),
            "the fresh post-reconnect DATA arrives");

        cts.Cancel();
        await run;

        var session1Frames = session1.Sent.ToList();
        var firstSnapshotIdx = session1Frames.FindIndex(f => f.Type == SessionFrameType.Snapshot);
        var firstDataIdx = session1Frames.FindIndex(f => f.Type == SessionFrameType.Data);
        firstSnapshotIdx.Should().BeGreaterThanOrEqualTo(0, "the reconnect opens with a snapshot");
        if (firstDataIdx >= 0)
        {
            firstSnapshotIdx.Should().BeLessThan(firstDataIdx, "snapshot must precede any DATA on the reconnect (resync-not-replay)");
        }

        var staleIds = StaleDataExternalIds(session1Frames).ToList();
        staleIds.Should().NotContain("dev-STALE-1", "a pre-disconnect DATA frame must never be replayed after the fresh snapshot");
        staleIds.Should().NotContain("dev-STALE-2", "a pre-disconnect DATA frame stranded in the outbound channel must be drained, not flushed after the reconnect snapshot");
        staleIds.Should().Contain("dev-FRESH", "only fresh post-reconnect DATA should flow on the reconnect");
    }

    private static IEnumerable<string> StaleDataExternalIds(IEnumerable<SessionEnvelope> frames) =>
        frames.Where(f => f.Type == SessionFrameType.Data)
              .Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f).Payload?.ExternalId)
              .Where(id => id is not null)
              .Select(id => id!);

    private sealed class ScriptedTransportFactory : IWorkloadClientTransportFactory
    {
        private readonly ConcurrentQueue<ScriptedTransport> created = new();
        private readonly Channel<ScriptedTransport> handed = Channel.CreateUnbounded<ScriptedTransport>();

        public IWorkloadClientTransport Create()
        {
            var t = new ScriptedTransport();
            created.Enqueue(t);
            handed.Writer.TryWrite(t);
            return t;
        }

        public async Task<ScriptedTransport> NextConnectionAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await handed.Reader.WaitToReadAsync(cts.Token);
            handed.Reader.TryRead(out var t);
            return t!;
        }
    }

    private sealed class ScriptedTransport : IWorkloadClientTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private readonly ConcurrentQueue<SessionEnvelope> sent = new();
        private readonly SemaphoreSlim sendGate = new(1, 1);
        private volatile bool paused;
        private int sendAttemptsAfterPause;

        public IReadOnlyList<SessionEnvelope> Sent => sent.ToArray();
        public bool HasSnapshot => sent.Any(f => f.Type == SessionFrameType.Snapshot);
        public int SendAttemptsAfterPause => Volatile.Read(ref sendAttemptsAfterPause);

        public void QueueInbound(SessionEnvelope envelope) =>
            inbound.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(envelope));

        public void QueueHelloAck(ProtocolRange protocol) =>
            QueueInbound(SessionProtocol.CreateHelloAck(new HelloAckFrame(protocol, 30, Guid.NewGuid().ToString())));

        public void PauseSends()
        {
            paused = true;
            sendGate.Wait();
        }

        public void Disconnect()
        {
            inbound.Writer.TryComplete();
            if (paused)
            {
                paused = false;
                try { sendGate.Release(); } catch (SemaphoreFullException) { }
            }
        }

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            if (paused)
            {
                Interlocked.Increment(ref sendAttemptsAfterPause);
                await sendGate.WaitAsync(cancellationToken);
                sendGate.Release();
                throw new WebSocketException("connection dropped while paused");
            }

            var parsed = SessionProtocol.Parse(utf8Frame.Span);
            if (parsed.IsSuccess && parsed.Envelope is { } env)
            {
                sent.Enqueue(env);
            }

            await Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (await inbound.Reader.WaitToReadAsync(cancellationToken) && inbound.Reader.TryRead(out var frame))
                {
                    return frame;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ChannelClosedException)
            {
            }

            return null;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken)
        {
            inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

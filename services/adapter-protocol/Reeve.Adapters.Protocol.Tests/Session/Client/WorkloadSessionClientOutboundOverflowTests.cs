using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public sealed class WorkloadSessionClientOutboundOverflowTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    private static readonly AdapterHealthMessage Health = new("acme", Instance.ToString(), AdapterStatus.Online, "1.0.0", ["acme"]);

    private enum HealthPublish
    {
        Never,
        BeforeTheFlood,
        DroppedByTheFlood,
    }

    [Fact]
    public async Task A_frame_dropped_on_a_full_buffer_is_reported_and_repaired_by_a_fresh_snapshot_and_the_last_health_on_the_live_session()
    {
        var (published, transport) = await OverflowAndRepairAsync(HealthPublish.BeforeTheFlood);

        published.Should().Contain(false, "a frame the full buffer could not take is reported as not published");
        transport.Types.TakeLast(3).Should().Equal([SessionFrameType.Snapshot, SessionFrameType.Data, SessionFrameType.Data],
            "the repair snapshot follows the drained backlog, then the last health because a snapshot carries none");
        transport.Kinds.TakeLast(2).Should().Equal(SessionDataKinds.Health, SessionDataKinds.State);
    }

    [Fact]
    public async Task A_health_frame_the_full_buffer_dropped_is_re_sent_after_the_repair_snapshot()
    {
        var (published, transport) = await OverflowAndRepairAsync(HealthPublish.DroppedByTheFlood);

        published.Last().Should().BeFalse("the health frame itself was the one the full buffer dropped");
        transport.Kinds.Count(k => k == SessionDataKinds.Health).Should().Be(1);
        transport.Kinds.TakeLast(2).Should().Equal(SessionDataKinds.Health, SessionDataKinds.State);
        transport.Types.TakeLast(3).First().Should().Be(SessionFrameType.Snapshot);
    }

    [Fact]
    public async Task A_repair_sends_no_health_when_the_adapter_never_published_one()
    {
        var (published, transport) = await OverflowAndRepairAsync(HealthPublish.Never);

        published.Should().Contain(false);
        transport.Types.TakeLast(2).Should().Equal(SessionFrameType.Snapshot, SessionFrameType.Data);
        transport.Kinds.Should().NotContain(SessionDataKinds.Health);
    }

    [Fact]
    public async Task A_health_cleared_with_the_queue_on_connect_is_sent_after_the_connect_snapshot()
    {
        var transport = new GatedTransport();
        transport.OpenDataGate();
        await using var client = NewClient(transport, new TestSessionOwner());
        using var cts = new CancellationTokenSource();

        client.PublishAsync(Health).Should().BeTrue();
        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.Kinds.Contains(SessionDataKinds.Health), "the last health follows the connect snapshot");
        cts.Cancel();
        await run;

        transport.Types.Should().Equal(SessionFrameType.Snapshot, SessionFrameType.Data);
        transport.Kinds.Last().Should().Be(SessionDataKinds.Health);
    }

    private static WorkloadSessionClient NewClient(GatedTransport transport, TestSessionOwner owner) =>
        new(
            new WorkloadSessionOptions
            {
                GatewayUrl = new Uri($"ws://in-memory/ws/workloads/{Instance}"),
                WorkloadToken = "rwt_test-token",
                InstanceId = Instance.ToString(),
                AppVersion = "1.0.0",
                SpecHash = "sha256:deadbeef",
                Protocol = new ProtocolRange("1", "1")
            },
            new SingleTransportFactory(transport),
            owner,
            delay: (_, ct) => Task.Delay(Timeout.Infinite, ct));

    private static async Task<(IReadOnlyList<bool> Published, GatedTransport Transport)> OverflowAndRepairAsync(HealthPublish health)
    {
        var transport = new GatedTransport();
        await using var client = NewClient(transport, new TestSessionOwner());
        using var cts = new CancellationTokenSource();

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.Types.Contains(SessionFrameType.Snapshot), "the session is serving");

        var published = new List<bool>();
        if (health == HealthPublish.BeforeTheFlood)
        {
            published.Add(client.PublishAsync(Health));
        }

        published.Add(client.PublishAsync(State(0)));
        await AsyncWait.UntilAsync(() => transport.HoldsData, "the pump holds a frame at the closed gate, so only the buffer takes the flood");
        published.AddRange(Enumerable.Range(1, 1099).Select(i => client.PublishAsync(State(i))));
        if (health == HealthPublish.DroppedByTheFlood)
        {
            published.Add(client.PublishAsync(Health));
        }

        transport.OpenDataGate();
        await AsyncWait.UntilAsync(() => transport.Types.Count(t => t == SessionFrameType.Snapshot) == 2, "the repair snapshot is sent");

        client.PublishAsync(new DeviceStateMessage("after-repair", new Dictionary<string, object> { ["on"] = true })).Should().BeTrue();
        var expectedData = published.Count(p => p) + (health == HealthPublish.Never ? 0 : 1) + 1;
        await AsyncWait.UntilAsync(() => transport.Types.Count(t => t == SessionFrameType.Data) == expectedData,
            "a frame published after the repair is sent once everything the repair sends is on the wire");
        cts.Cancel();
        await run;

        return (published, transport);
    }

    private static DeviceStateMessage State(int i) => new($"dev-{i}", new Dictionary<string, object> { ["on"] = true });

    private sealed class SingleTransportFactory(GatedTransport first) : IWorkloadClientTransportFactory
    {
        private int created;

        public IWorkloadClientTransport Create() => Interlocked.Increment(ref created) == 1 ? first : new GatedTransport();
    }

    private sealed class GatedTransport : IWorkloadClientTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource dataGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<(SessionFrameType Type, string? Kind)> sent = new();
        private volatile bool holdsData;

        public GatedTransport() =>
            inbound.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(
                SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString()))));

        public IReadOnlyList<SessionFrameType> Types => sent.Select(s => s.Type).ToList();

        public IReadOnlyList<string?> Kinds => sent.Select(s => s.Kind).ToList();

        public bool HoldsData => holdsData;

        public void OpenDataGate() => dataGate.TrySetResult();

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            if (SessionProtocol.Parse(utf8Frame.Span) is not { IsSuccess: true, Envelope: { } envelope })
            {
                return;
            }

            if (envelope.Type == SessionFrameType.Data)
            {
                holdsData = true;
                await dataGate.Task.WaitAsync(cancellationToken);
            }

            if (envelope.Type is SessionFrameType.Data or SessionFrameType.Snapshot)
            {
                sent.Enqueue((envelope.Type, envelope.DataKind));
            }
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

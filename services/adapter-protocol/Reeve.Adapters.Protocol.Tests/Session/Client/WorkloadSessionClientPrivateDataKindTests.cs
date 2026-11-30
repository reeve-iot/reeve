using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public sealed class WorkloadSessionClientPrivateDataKindTests
{
    private const string PrivateKind = "acme.radio-health";

    private static readonly Guid Instance = Guid.NewGuid();

    [Fact]
    public async Task A_private_kind_reaches_the_session_after_the_snapshot_with_its_kind_and_payload()
    {
        var transport = new RecordingTransport();
        transport.OpenDataGate();
        await using var client = NewClient(transport, NullWorkloadSessionObserver.Instance);
        using var cts = new CancellationTokenSource();

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.Types.Contains(SessionFrameType.Snapshot), "the session is serving");
        client.PublishAsync(new DownstreamPing("live", 1), PrivateKind, DownstreamJson.Default.DownstreamPing).Should().BeTrue();
        await AsyncWait.UntilAsync(() => transport.PrivatePings().Count == 1, "the private frame is sent");
        cts.Cancel();
        await run;

        transport.PrivatePings().Should().Equal("live");
        transport.Types.Should().Equal(SessionFrameType.Snapshot, SessionFrameType.Data);
    }

    [Theory]
    [InlineData(SessionDataKinds.State)]
    [InlineData(SessionDataKinds.Discovered)]
    [InlineData(SessionDataKinds.Health)]
    [InlineData("snapshot")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task A_reserved_or_blank_kind_is_refused(string? dataKind)
    {
        await using var client = NewClient(new RecordingTransport(), NullWorkloadSessionObserver.Instance);

        var publish = () => client.PublishAsync(new DownstreamPing("refused", 1), dataKind!, DownstreamJson.Default.DownstreamPing);

        publish.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("dataKind");
        client.PublishAsync(new DownstreamPing("control", 1), PrivateKind, DownstreamJson.Default.DownstreamPing).Should().BeTrue();
    }

    [Fact]
    public async Task A_frame_at_the_gateway_frame_limit_is_sent_and_one_byte_over_is_refused_instead_of_closing_the_session()
    {
        var transport = new RecordingTransport();
        transport.OpenDataGate();
        await using var client = NewClient(transport, NullWorkloadSessionObserver.Instance);
        using var cts = new CancellationTokenSource();
        var overhead = SessionProtocol.SerializeToUtf8Bytes(
            SessionProtocol.CreateData(new DownstreamPing("", 1), PrivateKind, DownstreamJson.Default.DownstreamPing)).Length;
        var atLimit = new string('x', SessionProtocol.MaxFrameBytes - overhead);

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.Types.Contains(SessionFrameType.Snapshot), "the session is serving");
        var overLimit = () => client.PublishAsync(new DownstreamPing(atLimit + "x", 1), PrivateKind, DownstreamJson.Default.DownstreamPing);

        overLimit.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("payload");
        client.PublishAsync(new DownstreamPing(atLimit, 1), PrivateKind, DownstreamJson.Default.DownstreamPing).Should().BeTrue();
        await AsyncWait.UntilAsync(() => transport.PrivatePings().Count == 1, "a frame at the limit is sent");
        cts.Cancel();
        await run;

        transport.PrivatePings().Should().ContainSingle().Which.Should().Be(atLimit);
        transport.PrivateFrameBytes().Should().Equal(SessionProtocol.MaxFrameBytes);
    }

    [Fact]
    public async Task A_frame_published_before_the_session_is_discarded_and_the_owner_re_publishes_after_the_connect_snapshot()
    {
        var transport = new RecordingTransport();
        transport.OpenDataGate();
        var observer = new RePublishingObserver();
        await using var client = NewClient(transport, observer);
        observer.Client = client;
        using var cts = new CancellationTokenSource();

        client.PublishAsync(new DownstreamPing("stale", 1), PrivateKind, DownstreamJson.Default.DownstreamPing).Should().BeTrue();
        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.PrivatePings().Count == 1, "the re-published frame is sent");
        cts.Cancel();
        await run;

        transport.PrivatePings().Should().Equal("current-1");
        transport.Types.Should().Equal(SessionFrameType.Snapshot, SessionFrameType.Data);
    }

    [Fact]
    public async Task A_private_frame_the_full_buffer_dropped_is_reported_and_not_re_sent_but_re_published_after_the_repair_snapshot()
    {
        var transport = new RecordingTransport();
        var observer = new RePublishingObserver();
        await using var client = NewClient(transport, observer);
        observer.Client = client;
        using var cts = new CancellationTokenSource();

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => transport.Types.Contains(SessionFrameType.Snapshot), "the session is serving");
        var published = Enumerable.Range(0, 1100)
            .Select(i => client.PublishAsync(new DownstreamPing($"flood-{i}", i), PrivateKind, DownstreamJson.Default.DownstreamPing))
            .ToList();
        transport.OpenDataGate();
        await AsyncWait.UntilAsync(() => transport.Types.Count(t => t == SessionFrameType.Snapshot) == 2, "the repair snapshot is sent");
        await AsyncWait.UntilAsync(() => transport.PrivatePings().Contains("current-2"), "the owner re-publishes after the repair snapshot");
        cts.Cancel();
        await run;

        published.Should().Contain(false, "a frame the full buffer could not take is reported as not published");
        var pings = transport.PrivatePings();
        pings.Where(p => p.StartsWith("flood-", StringComparison.Ordinal)).Should().HaveCount(published.Count(p => p),
            "no snapshot carries a private kind, so a dropped frame is never re-sent");
        pings.Should().StartWith(["current-1"]).And.EndWith("current-2");
        transport.Types.SkipWhile(t => t != SessionFrameType.Snapshot).Skip(1).SkipWhile(t => t != SessionFrameType.Snapshot)
            .Should().Equal(SessionFrameType.Snapshot, SessionFrameType.Data);
    }

    private static WorkloadSessionClient NewClient(RecordingTransport transport, IWorkloadSessionObserver observer) =>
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
            new TestSessionOwner(),
            observer,
            delay: (_, ct) => Task.Delay(Timeout.Infinite, ct));

    private sealed class RePublishingObserver : IWorkloadSessionObserver
    {
        private int snapshots;

        public WorkloadSessionClient? Client { get; set; }

        public void OnSnapshotSent(SnapshotPayload snapshot) =>
            Client!.PublishAsync(new DownstreamPing($"current-{Interlocked.Increment(ref snapshots)}", 0), PrivateKind,
                DownstreamJson.Default.DownstreamPing);
    }

    private sealed class SingleTransportFactory(RecordingTransport first) : IWorkloadClientTransportFactory
    {
        private int created;

        public IWorkloadClientTransport Create() => Interlocked.Increment(ref created) == 1 ? first : new RecordingTransport();
    }

    private sealed class RecordingTransport : IWorkloadClientTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource dataGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<SessionEnvelope> sent = new();
        private readonly ConcurrentQueue<int> privateFrameBytes = new();

        public RecordingTransport() =>
            inbound.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(
                SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString()))));

        public IReadOnlyList<SessionFrameType> Types => sent.Select(s => s.Type).ToList();

        public IReadOnlyList<string?> Kinds => sent.Where(s => s.Type == SessionFrameType.Data).Select(s => s.DataKind).ToList();

        public IReadOnlyList<string> PrivatePings() =>
            sent.Where(s => s.Type == SessionFrameType.Data && s.DataKind == PrivateKind)
                .Select(s => s.Payload!.Value.Deserialize(DownstreamJson.Default.DownstreamPing)!.PingId)
                .ToList();

        public IReadOnlyList<int> PrivateFrameBytes() => privateFrameBytes.ToList();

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
                await dataGate.Task.WaitAsync(cancellationToken);
            }

            if (envelope.Type is SessionFrameType.Data or SessionFrameType.Snapshot)
            {
                if (envelope.DataKind == PrivateKind)
                {
                    privateFrameBytes.Enqueue(utf8Frame.Length);
                }

                sent.Enqueue(envelope);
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

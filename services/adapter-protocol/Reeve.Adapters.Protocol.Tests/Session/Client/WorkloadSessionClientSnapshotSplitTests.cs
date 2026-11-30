using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public sealed class WorkloadSessionClientSnapshotSplitTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    private static WorkloadSessionOptions Options() => new()
    {
        GatewayUrl = new Uri($"ws://in-memory/ws/workloads/{Instance}"),
        WorkloadToken = "rwt_test-token",
        InstanceId = Instance.ToString(),
        AppVersion = "1.0.0",
        SpecHash = "sha256:deadbeef",
        Protocol = new ProtocolRange("1", "1")
    };

    private static Task NeverReconnect(TimeSpan _, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);

    [Fact]
    public async Task A_snapshot_above_the_gateway_cap_goes_out_as_several_frames_under_it()
    {
        var devices = Enumerable.Range(0, 1500)
            .Select(i => new DiscoveredDeviceMessage($"dev-{i}", "acme", Metadata: new Dictionary<string, object> { ["blob"] = new string('x', 1000) }))
            .ToList();
        var transport = new RecordingTransport();
        await using var client = new WorkloadSessionClient(
            Options(), new SingleTransportFactory(transport), new TestSessionOwner(new SnapshotPayload(devices, [])), delay: NeverReconnect);
        using var cts = new CancellationTokenSource();

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(
            () => transport.Snapshots.Sum(s => SessionProtocol.TryReadPayload<SnapshotPayload>(s.Frame).Payload!.Devices.Count) == devices.Count,
            "every device reached the gateway");
        cts.Cancel();
        await run;

        transport.Snapshots.Should().HaveCountGreaterThan(1);
        transport.Snapshots.Should().NotBeEmpty().And.OnlyContain(s => s.Bytes <= SessionProtocol.MaxFrameBytes);
        transport.Snapshots
            .SelectMany(s => SessionProtocol.TryReadPayload<SnapshotPayload>(s.Frame).Payload!.Devices)
            .Select(d => d.ExternalId)
            .Should().Equal(devices.Select(d => d.ExternalId));
    }

    [Fact]
    public async Task An_entry_that_cannot_fit_a_frame_fails_the_session_loudly_and_sends_no_snapshot()
    {
        var huge = new DiscoveredDeviceMessage("huge", "acme",
            Metadata: new Dictionary<string, object> { ["blob"] = new string('x', SessionProtocol.MaxFrameBytes) });
        var transport = new RecordingTransport();
        var observer = new FaultObserver();
        await using var client = new WorkloadSessionClient(
            Options(), new SingleTransportFactory(transport), new TestSessionOwner(new SnapshotPayload([huge], [])), observer, delay: NeverReconnect);
        using var cts = new CancellationTokenSource();

        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => !observer.Faults.IsEmpty, "the oversized entry is reported");
        cts.Cancel();
        await run;

        observer.Faults.First().Should().BeOfType<SnapshotEntryTooLargeException>();
        transport.Snapshots.Should().BeEmpty();
    }

    private sealed class FaultObserver : IWorkloadSessionObserver
    {
        public ConcurrentQueue<Exception> Faults { get; } = new();

        public void OnSessionFaulted(Exception exception) => Faults.Enqueue(exception);
    }

    private sealed class SingleTransportFactory(RecordingTransport first) : IWorkloadClientTransportFactory
    {
        private int created;

        public IWorkloadClientTransport Create() => Interlocked.Increment(ref created) == 1 ? first : new RecordingTransport();
    }

    private sealed class RecordingTransport : IWorkloadClientTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private readonly ConcurrentQueue<(SessionEnvelope Frame, int Bytes)> sent = new();

        public RecordingTransport() =>
            inbound.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(
                SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString()))));

        public IReadOnlyList<(SessionEnvelope Frame, int Bytes)> Snapshots =>
            sent.Where(s => s.Frame.Type == SessionFrameType.Snapshot).ToList();

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            if (SessionProtocol.Parse(utf8Frame.Span) is { IsSuccess: true, Envelope: { } envelope })
            {
                sent.Enqueue((envelope, utf8Frame.Length));
            }

            return Task.CompletedTask;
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

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientPreHandshakeFrameTests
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
    public async Task A_command_that_arrives_before_the_hello_ack_still_reaches_the_owner_and_is_acked()
    {
        var transport = new ScriptedTransport();
        var owner = new TestSessionOwner();
        var observer = new RecordingObserver();
        await using var client = new WorkloadSessionClient(
            OptionsFor(), new SingleTransportFactory(transport), owner, observer, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        var command = new AdapterCommand("turnOn", Guid.NewGuid(), "{}");
        var commandEnvelope = SessionProtocol.CreateCommand(command);
        transport.QueueInbound(commandEnvelope);
        transport.QueueHelloAck();

        await AsyncWait.UntilAsync(() => owner.HandledCommands.Count >= 1, "the pre-ack command reached the owner");

        cts.Cancel();
        await run;

        owner.HandledCommands.Should().ContainSingle().Which.CommandKind.Should().Be("turnOn");
        transport.Sent
            .Where(f => f.Type == SessionFrameType.Ack)
            .Select(f => SessionProtocol.TryReadPayload<AckFrame>(f).Payload?.AckedMessageId)
            .Should().Contain(commandEnvelope.MessageId, "a replayed command is acked exactly like any other");
        observer.Dropped.Should().BeEmpty("a single buffered frame is well inside the replay budget");
    }

    [Fact]
    public async Task A_pre_ack_flood_past_the_replay_budget_is_dropped_but_never_silently()
    {
        const int budget = 64;
        const int overflow = 5;

        var transport = new ScriptedTransport();
        var owner = new TestSessionOwner();
        var observer = new RecordingObserver();
        await using var client = new WorkloadSessionClient(
            OptionsFor(), new SingleTransportFactory(transport), owner, observer, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        for (var i = 0; i < budget + overflow; i++)
        {
            transport.QueueInbound(SessionProtocol.CreateCommand(new AdapterCommand("turnOn", Guid.NewGuid(), $"{{\"i\":{i}}}")));
        }

        transport.QueueHelloAck();

        await AsyncWait.UntilAsync(() => owner.HandledCommands.Count >= budget, "every buffered command was replayed");
        await AsyncWait.UntilAsync(() => observer.Dropped.Count >= overflow, "every unbuffered frame was reported");

        cts.Cancel();
        await run;

        owner.HandledCommands.Should().HaveCount(budget, "the buffer is bounded so a wedged server cannot allocate without bound");
        observer.Dropped.Should().HaveCount(overflow)
            .And.NotBeEmpty().And.OnlyContain(d => d.Type == SessionFrameType.Command,
                "what the budget refuses must still be visible to the adapter — a dropped command is a data-plane loss, not a delay");
    }

    [Fact]
    public async Task A_heartbeat_before_the_hello_ack_is_still_ignored_rather_than_replayed()
    {
        var transport = new ScriptedTransport();
        var owner = new TestSessionOwner();
        var observer = new RecordingObserver();
        await using var client = new WorkloadSessionClient(
            OptionsFor(), new SingleTransportFactory(transport), owner, observer, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        transport.QueueInbound(SessionProtocol.CreateHeartbeat());
        transport.QueueHelloAck();

        await AsyncWait.UntilAsync(() => transport.SentTypes.Contains(SessionFrameType.Snapshot), "the handshake completed");

        cts.Cancel();
        await run;

        transport.SentTypes.Should().NotContain(SessionFrameType.Heartbeat,
            "a pre-ack heartbeat carries nothing to replay, so it must not produce a reply after the fact");
        observer.Dropped.Should().BeEmpty("an ignored heartbeat is not a data-plane loss and must not be reported as one");
    }

    private sealed class ScriptedTransport : IWorkloadClientTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();

        public ConcurrentQueue<SessionEnvelope> Sent { get; } = new();

        public IReadOnlyCollection<SessionFrameType> SentTypes => Sent.Select(f => f.Type).ToList();

        public void QueueInbound(SessionEnvelope envelope) =>
            inbound.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(envelope));

        public void QueueHelloAck() =>
            QueueInbound(SessionProtocol.CreateHelloAck(new HelloAckFrame(new ProtocolRange("1", "1"), 30, Guid.NewGuid().ToString())));

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            var parsed = SessionProtocol.Parse(utf8Frame.ToArray());
            if (parsed is { IsSuccess: true, Envelope: { } envelope })
            {
                Sent.Enqueue(envelope);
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

    private sealed class SingleTransportFactory(IWorkloadClientTransport transport) : IWorkloadClientTransportFactory
    {
        public IWorkloadClientTransport Create() => transport;
    }

    private sealed class RecordingObserver : IWorkloadSessionObserver
    {
        public ConcurrentQueue<(SessionFrameType Type, string? MessageId)> Dropped { get; } = new();

        public void OnPreHandshakeFrameDropped(SessionFrameType type, string? messageId) => Dropped.Enqueue((type, messageId));
    }
}

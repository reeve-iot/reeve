using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientConformanceTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    private static WorkloadSessionOptions OptionsFor(Uri? gatewayUrl = null) => new()
    {
        GatewayUrl = gatewayUrl ?? new Uri($"ws://in-memory/ws/workloads/{Instance}"),
        WorkloadToken = "rwt_test-token",
        InstanceId = Instance.ToString(),
        AppVersion = "2.1.2",
        SpecHash = "sha256:deadbeef",
        Protocol = new ProtocolRange("1", "1"),
        ApiSchema = "canonical-v3"
    };

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    [Fact]
    public async Task Client_SendsHello_WithSpecHashEcho_ProtocolRange_And_InstanceId()
    {
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions { ExpectedInstanceId = Instance });
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.LastHello is not null, "the client should send a HELLO on connect");

        var hello = gateway.Recorder.LastHello!;
        hello.InstanceId.Should().Be(Instance.ToString());
        hello.AppVersion.Should().Be("2.1.2");
        hello.SpecHash.Should().Be("sha256:deadbeef");
        hello.Protocol.Should().Be(new ProtocolRange("1", "1"));
        hello.ApiSchema.Should().Be("canonical-v3");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_PushesSnapshot_BeforeAnyIncrementalData_OnFirstConnect()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.ConnectionCount >= 1, "client should connect");
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 1, "client must push a snapshot after HELLO");

        client.PublishAsync(new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = 1 }));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Data).Count >= 1,
            "the published incremental DATA frame should arrive");

        gateway.Recorder.SnapshotPrecededDataInSession(0).Should().BeTrue("snapshot-on-reconnect: SNAPSHOT precedes DATA");
        owner.SnapshotRequests.Should().BeGreaterThanOrEqualTo(1);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_Reconnects_AndPushesSnapshot_AfterForcedDisconnect()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.ConnectionCount >= 1, "initial connect");
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 1, "initial snapshot");

        await gateway.ForceDisconnectAsync();

        await AsyncWait.UntilAsync(() => gateway.Recorder.ConnectionCount >= 2, "client should reconnect after a disconnect");
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 2, "client must snapshot again on reconnect (resync-not-replay)");

        client.PublishAsync(new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = 2 }));
        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesForSession(1).Any(f => f.Type == SessionFrameType.Data),
            "post-reconnect DATA should arrive on the second session");

        gateway.Recorder.SnapshotPrecededDataInSession(1).Should().BeTrue("every (re)connect opens with a SNAPSHOT");
        owner.SnapshotRequests.Should().BeGreaterThanOrEqualTo(2, "snapshot is rebuilt from live state per reconnect");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_RespondsToServerHeartbeat_WithAHeartbeat()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");
        await gateway.SendHeartbeatAsync();

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Heartbeat).Count >= 1,
            "client should answer a server heartbeat with a heartbeat");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_SelfHeartbeats_AtNegotiatedCadence_WithoutAServerPrompt()
    {
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions { HeartbeatSeconds = 15 });
        var owner = new TestSessionOwner();

        var requestedIntervals = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        Task FastHeartbeat(TimeSpan interval, CancellationToken ct)
        {
            requestedIntervals.Enqueue(interval);
            return requestedIntervals.Count == 1 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct);
        }

        await using var client = new WorkloadSessionClient(
            OptionsFor(), gateway, owner, delay: NoDelay, heartbeatDelay: FastHeartbeat);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Heartbeat).Count >= 1,
            "the client should self-heartbeat at the negotiated cadence without any server prompt");

        gateway.Recorder.FramesOfType(SessionFrameType.Heartbeat).Should().NotBeEmpty();
        requestedIntervals.Should().Contain(TimeSpan.FromSeconds(15), "the client honours the HELLO_ACK-negotiated heartbeatSeconds");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_RoundTripsCommand_IntoCommandResponse_WithSameCorrelationId()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        var correlationId = Guid.NewGuid();
        await gateway.SendCommandAsync(new AdapterCommand("echo", correlationId, "\"payload\""));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == correlationId),
            "an inbound COMMAND should produce a COMMAND_RESPONSE");

        var response = gateway.Recorder.CommandResponses().Single(r => r.CorrelationId == correlationId);
        response.Success.Should().BeTrue();
        response.PayloadJson.Should().Be("\"payload\"");
        owner.HandledCommands.Should().ContainSingle(c => c.CorrelationId == correlationId);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_DeDupesADuplicateCommand_ByMessageId()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        var correlationId = Guid.NewGuid();
        var command = SessionProtocol.CreateCommand(new AdapterCommand("echo", correlationId, "\"once\""));
        await gateway.SendRawAsync(command);
        await gateway.SendRawAsync(command);

        var marker = Guid.NewGuid();
        await gateway.SendCommandAsync(new AdapterCommand("echo", marker, "\"marker\""));
        await AsyncWait.UntilAsync(
            () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == marker), "the marker command is answered");
        owner.HandledCommands.Count(c => c.CorrelationId == correlationId).Should().Be(1, "a duplicate messageId must be de-duped, not re-executed");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_Reconnects_WithFreshToken_OnReauthFrame_NotAnInBandHello()
    {
        var reauthReasons = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        await using var gateway = new TokenTrackingGateway();
        var owner = new TestSessionOwner();
        var observer = new CapturingObserver(reauthReasons);
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, observer, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 1, "initial handshake + snapshot complete");
        var connectionsBefore = gateway.Recorder.ConnectionCount;
        var tokenReadsBefore = gateway.TokenReads;

        await gateway.SendReauthAsync("near-expiry");

        await AsyncWait.UntilAsync(() => reauthReasons.Contains("near-expiry"), "the client should observe the reauth");
        await AsyncWait.UntilAsync(
            () => gateway.Recorder.ConnectionCount >= connectionsBefore + 1,
            "reauth should trigger a RECONNECT (a new fresh-socket handshake)");
        await AsyncWait.UntilAsync(
            () => gateway.TokenReads >= tokenReadsBefore + 1,
            "the reconnect must present a freshly-read token");
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 2, "the reconnect re-snapshots");

        gateway.Recorder.ProtocolViolations.Should().BeEmpty("the client must NOT re-send HELLO in-band on the live socket");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_RetriesConnect_WhenHelloAckWithheld_WithBoundedBackoff()
    {
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions { AutoAckHello = false });
        var owner = new TestSessionOwner();

        var scheduledDelays = new List<TimeSpan>();
        Task RecordingDelay(TimeSpan d, CancellationToken _)
        {
            lock (scheduledDelays) scheduledDelays.Add(d);
            return Task.CompletedTask;
        }

        var options = OptionsFor();
        options = new WorkloadSessionOptions
        {
            GatewayUrl = options.GatewayUrl,
            WorkloadToken = options.WorkloadToken,
            InstanceId = options.InstanceId,
            AppVersion = options.AppVersion,
            SpecHash = options.SpecHash,
            Protocol = options.Protocol,
            ApiSchema = options.ApiSchema,
            HelloAckTimeout = TimeSpan.FromMilliseconds(150),
            BackoffBaseDelay = TimeSpan.FromMilliseconds(500),
            BackoffMaxDelay = TimeSpan.FromSeconds(30)
        };

        await using var client = new WorkloadSessionClient(options, gateway, owner, delay: RecordingDelay, backoffSample: () => 0.999);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.AcceptedHellos.Count >= 3, "client should keep retrying the handshake");
        await AsyncWait.UntilAsync(() =>
        {
            lock (scheduledDelays) return scheduledDelays.Count >= 3;
        }, "a backoff is scheduled between attempts");

        cts.Cancel();
        await run;

        List<TimeSpan> snapshot;
        lock (scheduledDelays) snapshot = scheduledDelays.ToList();

        var backoff = new ReconnectBackoff(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30), () => 0.999);
        for (var i = 0; i < snapshot.Count; i++)
        {
            snapshot[i].Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30), "delay is capped");
            snapshot[i].Should().BeLessThanOrEqualTo(backoff.CeilingFor(i), "full-jitter draw is bounded by the ceiling");
        }

        snapshot[1].Should().BeGreaterThanOrEqualTo(snapshot[0] - TimeSpan.FromMilliseconds(1),
            "ceilings climb (attempt 1's ceiling ≥ attempt 0's)");
    }

    private sealed class CapturingObserver(System.Collections.Concurrent.ConcurrentQueue<string?> reauths) : IWorkloadSessionObserver
    {
        public void OnReauthRequested(string? reason) => reauths.Enqueue(reason);
    }

    private sealed class TokenTrackingGateway : IWorkloadClientTransportFactory, IAsyncDisposable
    {
        private readonly MockWorkloadGateway inner = new();
        private int tokenReads;

        public int TokenReads => Volatile.Read(ref tokenReads);
        public GatewayFrameRecorder Recorder => inner.Recorder;

        public IWorkloadClientTransport Create()
        {
            Interlocked.Increment(ref tokenReads);
            return inner.Create();
        }

        public Task SendReauthAsync(string? reason) => inner.SendReauthAsync(reason);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

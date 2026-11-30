using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientCommandConcurrencyTests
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
    public async Task ASlowCommandHandler_DoesNotBlockTheNextCommand()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new BlockingSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        var slowId = Guid.NewGuid();
        var fastId = Guid.NewGuid();

        await gateway.SendRawAsync(SessionProtocol.CreateCommand(new AdapterCommand("slow", slowId, "\"x\"")));
        await AsyncWait.UntilAsync(() => owner.Started.Contains("slow"), "the slow handler is running");

        await gateway.SendRawAsync(SessionProtocol.CreateCommand(new AdapterCommand("fast", fastId, "\"y\"")));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == fastId),
            "a later command completes while an earlier handler is still running");
        owner.SlowIsStillRunning.Should().BeTrue("the assertion above is only meaningful while slow is blocked");

        owner.ReleaseSlow();
        await AsyncWait.UntilAsync(
            () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == slowId),
            "the slow command still answers once its handler finishes");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task ASlowCommandHandler_DoesNotStallHeartbeatReplies()
    {
        await using var gateway = new MockWorkloadGateway();
        var owner = new BlockingSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        await gateway.SendRawAsync(SessionProtocol.CreateCommand(new AdapterCommand("slow", Guid.NewGuid(), "\"x\"")));
        await AsyncWait.UntilAsync(() => owner.Started.Contains("slow"), "the slow handler is running");

        var heartbeatsBefore = gateway.Recorder.FramesOfType(SessionFrameType.Heartbeat).Count;
        await gateway.SendHeartbeatAsync();

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Heartbeat).Count > heartbeatsBefore,
            "the heartbeat is answered while a command handler is blocked");
        owner.SlowIsStillRunning.Should().BeTrue("the assertion above is only meaningful while slow is blocked");

        owner.ReleaseSlow();
        cts.Cancel();
        await run;
    }

    private sealed class BlockingSessionOwner : IWorkloadSessionOwner
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int slowRunning;

        public ConcurrentBag<string> Started { get; } = new();

        public bool SlowIsStillRunning => Volatile.Read(ref slowRunning) > 0;

        public void ReleaseSlow() => release.TrySetResult();

        public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SnapshotPayload(Array.Empty<DiscoveredDeviceMessage>(), Array.Empty<DeviceStateMessage>()));

        public async ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
        {
            Started.Add(command.CommandKind);
            if (command.CommandKind == "slow")
            {
                Interlocked.Increment(ref slowRunning);
                try
                {
                    await release.Task.WaitAsync(cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref slowRunning);
                }
            }

            return new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: command.PayloadJson);
        }
    }
}

using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class MockGatewayHelloAckTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static WorkloadSessionOptions OptionsFor(ProtocolRange clientProtocol) => new()
    {
        GatewayUrl = new Uri($"ws://in-memory/ws/workloads/{Instance}"),
        WorkloadToken = "rwt_test-token",
        InstanceId = Instance.ToString(),
        AppVersion = "2.1.2",
        SpecHash = "sha256:deadbeef",
        Protocol = clientProtocol,
        ApiSchema = "canonical-v3"
    };

    [Fact]
    public async Task HelloAck_CarriesTheConfiguredServerRange_NotTheClientEcho()
    {
        var serverRange = new ProtocolRange("3", "2");
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions
        {
            ExpectedInstanceId = Instance,
            ServerProtocol = serverRange
        });
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(new ProtocolRange("1", "1")), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.LastHelloAck is not null, "the gateway should send a HELLO_ACK on handshake");

        var ack = gateway.Recorder.LastHelloAck!;
        ack.Protocol.Should().Be(serverRange, "the HELLO_ACK carries the SERVER's own range, not the client's echoed range");
        ack.Protocol.Should().NotBe(new ProtocolRange("1", "1"), "the client's advertised range must not be echoed back as the ack range");

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task IsEstablished_StaysFalse_UntilTheHelloAckIsOnTheWire()
    {
        var reachedTheGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTheAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions
        {
            ExpectedInstanceId = Instance,
            HoldHelloAck = async ct =>
            {
                reachedTheGate.TrySetResult();
                await releaseTheAck.Task.WaitAsync(ct);
            }
        });
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(new ProtocolRange("1", "1")), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        try
        {
            await reachedTheGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
            gateway.CurrentSession!.IsEstablished.Should().BeFalse(
                "the HELLO is accepted but the ack has not been sent, so the handshake is not complete");

            releaseTheAck.SetResult();
            await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "the ack reached the wire");

            var correlationId = Guid.NewGuid();
            await gateway.SendCommandAsync(new AdapterCommand("echo", correlationId, "\"payload\""));
            await AsyncWait.UntilAsync(
                () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == correlationId),
                "a COMMAND sent once the session reports established must reach the owner");
        }
        finally
        {
            releaseTheAck.TrySetResult();
            cts.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task HelloAck_DefaultsToTheRealGatewayServerRange_OfOneOne()
    {
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions { ExpectedInstanceId = Instance });
        var owner = new TestSessionOwner();
        await using var client = new WorkloadSessionClient(OptionsFor(new ProtocolRange("1", "1")), gateway, owner, delay: NoDelay);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.LastHelloAck is not null, "the gateway should send a HELLO_ACK on handshake");

        gateway.Recorder.LastHelloAck!.Protocol.Should().Be(new ProtocolRange("1", "1"),
            "the mock's default server range mirrors the real gateway's BackendRange (\"1\",\"1\")");

        cts.Cancel();
        await run;
    }
}

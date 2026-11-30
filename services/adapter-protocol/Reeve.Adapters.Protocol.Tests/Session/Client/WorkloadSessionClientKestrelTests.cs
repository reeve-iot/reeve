using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class WorkloadSessionClientKestrelTests
{
    [Fact]
    public async Task Client_HandshakesAndSnapshots_OverARealSocket_WithBearerHeader()
    {
        var instance = Guid.NewGuid();
        const string token = "rwt_kestrel-token";

        await using var gateway = await KestrelMockGateway.StartAsync(new MockGatewayOptions
        {
            ExpectedInstanceId = instance,
            ExpectedBearerToken = token
        });

        var options = new WorkloadSessionOptions
        {
            GatewayUrl = gateway.GatewayUrl,
            WorkloadToken = token,
            InstanceId = instance.ToString(),
            AppVersion = "2.1.2",
            SpecHash = "sha256:kestrel",
            Protocol = new ProtocolRange("1", "1")
        };

        var owner = new TestSessionOwner();
        var factory = new ClientWebSocketTransportFactory(gateway.GatewayUrl, token);
        await using var client = new WorkloadSessionClient(options, factory, owner,
            delay: (_, _) => Task.CompletedTask);

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        await AsyncWait.UntilAsync(() => gateway.Recorder.LastHello is not null, "HELLO over the real socket");
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count >= 1, "snapshot over the real socket");

        gateway.Recorder.LastHello!.SpecHash.Should().Be("sha256:kestrel");

        var correlationId = Guid.NewGuid();
        await gateway.SendCommandAsync(new AdapterCommand("echo", correlationId, "\"hi\""));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.CommandResponses().Any(r => r.CorrelationId == correlationId),
            "COMMAND_RESPONSE over the real socket");

        cts.Cancel();
        await run;
    }
}

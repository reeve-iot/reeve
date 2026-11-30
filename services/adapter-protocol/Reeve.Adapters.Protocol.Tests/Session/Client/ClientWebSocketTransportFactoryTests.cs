using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class ClientWebSocketTransportFactoryTests
{
    private static readonly Uri GatewayUri = new("wss://gateway.example/ws/workloads/00000000-0000-0000-0000-000000000001");

    [Fact]
    public void Create_ReReadsToken_OnEveryConnectionAttempt()
    {
        var reads = 0;
        var tokens = new[] { "rwt_first", "rwt_second", "rwt_third" };
        var factory = new ClientWebSocketTransportFactory(GatewayUri, () => tokens[reads++]);

        _ = factory.Create();
        _ = factory.Create();
        _ = factory.Create();

        reads.Should().Be(3, "the token provider is invoked once per Create() — reconnect re-reads the credential");
    }

    [Fact]
    public void Create_FixedTokenOverload_StillWorks_AndDoesNotThrow()
    {
        var factory = new ClientWebSocketTransportFactory(GatewayUri, "rwt_fixed");

        var act = () => factory.Create();
        act.Should().NotThrow();
    }
}

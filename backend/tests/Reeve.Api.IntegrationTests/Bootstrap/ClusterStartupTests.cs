using AwesomeAssertions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class ClusterStartupTests : IAsyncLifetime
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);

    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task A_missing_replica_id_refuses_the_host_before_it_is_built()
    {
        using var host = Start(ServingEnvironment(replicaId: null, "00:00:30", out _));

        var exitCode = await host.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().NotBe(0, host.Log);
        host.Log.Should().Contain("REPLICA_ID");
    }

    private Dictionary<string, string> ServingEnvironment(string? replicaId, string leaseTtl, out int port) =>
        ChildHostEnvironment.Serving(fixture, replicaId, leaseTtl, out port);

    private static ChildHost Start(Dictionary<string, string> environment, params string[] arguments) =>
        ChildHost.Start(environment, arguments);
}

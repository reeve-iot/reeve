using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendTestClusterHostedServiceTests
{
    [Fact]
    public async Task A_hosted_service_of_a_replica_calls_grains_while_it_starts_and_while_it_stops()
    {
        await using var cluster = await BackendTestCluster.StartAsync(
            2,
            services => services.AddSingleton<Caller>().AddHostedService(provider => provider.GetRequiredService<Caller>()));
        var leaving = cluster.Silos[1];
        var caller = leaving.Main.GetRequiredService<Caller>();

        caller.SiloAtStart.Should().Be(leaving.Name);
        caller.SiloAtStop.Should().BeNull();
        await cluster.StopAsync(leaving);

        caller.SiloAtStop.Should().Be(leaving.Name);
    }

    private sealed class Caller(IBackendCluster backend) : IHostedService
    {
        public string? SiloAtStart { get; private set; }

        public string? SiloAtStop { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken) => SiloAtStart = await AskAsync("start");

        public async Task StopAsync(CancellationToken cancellationToken) => SiloAtStop = await AskAsync("stop");

        private async Task<string> AskAsync(string moment) =>
            (await backend.Grains.GetGrain<ILocalProbeGrain>($"{moment}-{Guid.NewGuid():N}").WhereAsync()).Silo;
    }
}

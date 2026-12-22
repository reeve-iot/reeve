using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolReconcilerTests : IAsyncLifetime
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ReeveApiFactory factory;
    private readonly ObservationLog observations = new();
    private WebApplicationFactory<Program> host = null!;

    public PoolReconcilerTests(ReeveApiFactory factory) => this.factory = factory;

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        host = PoolClusterRig.WithPermits(factory, PoolClusterRig.RoomyPermits, services => services.AddSingleton<IPoolObservationSink>(observations), reconcile: true);
        await host.Services.WaitUntilServingAsync();
    }

    public ValueTask DisposeAsync() => host.DisposeAsync();

    [Fact]
    public async Task A_serving_replica_ensures_the_supervisor_of_a_connected_pool_with_the_head_of_the_generation_it_committed()
    {
        var rig = new PoolClusterRig(factory, () => host);
        var pool = await rig.DeployAsync();
        await using var silo = await StartSiloAsync(pool);
        using var guard = new CancellationTokenSource(HangGuard);

        var observed = await observations.FirstAsync(guard.Token);

        observed.PoolBuild.Should().NotBeNullOrEmpty();
        observed.Generation.Should().Be(host.Services.GetRequiredService<Reeve.Application.Generations.IConfigView<PluginConfig>>().Current.Number);
    }

    private static async Task<StartedSilo> StartSiloAsync(PoolClusterRig.Pool pool)
    {
        var identity = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        var siloPort = ((IPEndPoint)first.LocalEndpoint).Port;
        var gatewayPort = ((IPEndPoint)second.LocalEndpoint).Port;
        first.Stop();
        second.Stop();
        var endpoints = new PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null);
        var files = PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-reconciler-" + Guid.NewGuid().ToString("N")));
        files.Prepare();
        var plan = new PoolSiloPlan(identity, pool.Backend, endpoints, new PoolAdvertisementChoice.Advertised(IPAddress.Loopback, siloPort, gatewayPort), PoolBuild.Current, files);
        var silo = await PoolSilo.StartAsync(plan, new NoLogs(), CancellationToken.None).WaitAsync(HangGuard);
        return new StartedSilo(silo);
    }

    private sealed class ObservationLog : IPoolObservationSink
    {
        private readonly TaskCompletionSource<PoolObserved> first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PoolObserved> FirstAsync(CancellationToken cancellationToken) => first.Task.WaitAsync(cancellationToken);

        public void Apply(string poolId, PoolObserved observed) => first.TrySetResult(observed);

        public void Refuse(string poolId, IReadOnlyList<RefusedInstance> refused)
        {
        }

        public void Lose(IReadOnlySet<string> poolIds)
        {
        }

        public void Retain(IReadOnlySet<string> known)
        {
        }
    }

    private sealed record StartedSilo(PoolSilo Silo) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Silo.DisposeAsync();
    }

    private sealed class NoLogs : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}

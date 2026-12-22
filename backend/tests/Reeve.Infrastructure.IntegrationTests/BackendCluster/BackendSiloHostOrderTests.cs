using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendSiloHostOrderTests : IAsyncLifetime
{
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(0);

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task The_silo_is_active_before_a_service_registered_earlier_starts_and_stops_after_it()
    {
        using var host = ProductionHost();
        var witness = host.Services.GetRequiredService<Witness>();

        await host.StartAsync();
        var active = await cluster.ActiveSiloNamesAsync();
        await host.StopAsync();

        witness.HostsAtStart.Should().Be(1);
        witness.HostsAtStop.Should().Be(1);
        active.Should().Equal("backend/2.0.0/replica-a");
        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_whose_start_fails_after_the_silo_joined_leaves_the_cluster_when_it_is_disposed()
    {
        var host = ProductionHost(services => services.AddHostedService<FailingService>());

        var start = () => host.StartAsync();
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("the service cannot start");
        (await cluster.ActiveSiloNamesAsync()).Should().HaveCount(1);
        await ((IAsyncDisposable)host).DisposeAsync();

        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_stop_returns_only_when_the_silo_has_left_the_cluster()
    {
        using var host = ProductionHost();
        await host.StartAsync();
        var silo = host.Services.GetServices<IHostedService>().OfType<BackendSiloHost>().Single();

        var first = silo.StoppedAsync(CancellationToken.None);
        await silo.StoppedAsync(CancellationToken.None);

        (await cluster.ActiveSiloNamesAsync()).Should().BeEmpty();
        await first;
    }

    private IHost ProductionHost(Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ReplicaIdResolver.EnvironmentKey] = "replica-a",
            [BackendClusterOptions.AdvertisedAddressSetting] = "127.0.0.1",
            [BackendClusterOptions.SiloPortSetting] = SiloPorts.NextSetting(),
        });
        var version = Substitute.For<IAppVersionProvider>();
        version.InformationalVersion.Returns("2.0.0");
        builder.Services.AddSingleton(version);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(cluster.Authority);
        builder.Services.Configure<OrleansDatabaseOptions>(options => options.ConnectionString = cluster.StoreConnectionString);
        builder.Services.AddSingleton<Witness>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Witness>());
        builder.Services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<IFatalErrorHandler>(new RecordingFatalErrorHandler())));
        builder.Services.AddBackendSilo(builder.Configuration);
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private sealed class Witness(IBackendCluster backend) : IHostedService
    {
        public int HostsAtStart { get; private set; }

        public int HostsAtStop { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken) => HostsAtStart = await CountAsync();

        public async Task StopAsync(CancellationToken cancellationToken) => HostsAtStop = await CountAsync();

        private async Task<int> CountAsync() =>
            (await backend.Grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true)).Count;
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("the service cannot start");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

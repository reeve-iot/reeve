using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PooledFeedForwarderCompositionTests
{
    [Fact]
    public async Task A_state_published_on_the_real_device_state_feed_reaches_the_grain_of_a_running_pooled_instance_through_the_hosted_forwarder()
    {
        var grains = new FeedGrains();
        var clients = Substitute.For<IPoolClients>();
        clients.For("pool-a").Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var owned = new FakeDeviceView();
        IServiceCollection services = null!;
        await using var provider = Compose(composed =>
        {
            services = composed;
            composed.AddPoolClusterStore();
            services.AddSingleton(new GrainPoolCallers(clients, new PooledBindings(), TimeProvider.System, _ => grains));
            services.AddSingleton<PooledFeedScopes, AllTypesFeedScopes>();
            services.AddSingleton<IConfigView<DeviceState>>(owned);
        });
        var instance = Guid.NewGuid();
        var device = Guid.NewGuid();
        owned.Own("0xdev", new OwnedDevice(Guid.NewGuid(), device, "Lock"));
        provider.GetRequiredService<PooledProxies>().Apply("pool-a", new PoolObserved(
            1, "build",
            [new ObservedInstance(instance, 1, new InstanceState.Running(
                [], new InstanceBuild("fixture.plugin", "sha", "digest", 1), ReadOnlyMemory<byte>.Empty,
                new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1))],
            new ObservationStamp(Guid.Empty, 1, 1)));
        var registered = services.Single(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(PooledFeedForwarder));
        var forwarder = (PooledFeedForwarder)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
        await forwarder.StartAsync(CancellationToken.None);

        await provider.GetRequiredService<InfrastructureDeviceStateFeed>()
            .PublishAsync(new DeviceStateSnapshot(device, "0xdev", "{}", DateTimeOffset.UnixEpoch, null), CancellationToken.None);
        await forwarder.StopAsync(CancellationToken.None);

        grains.Fed.Should().ContainSingle().Which.Should().Be(instance);
    }

    private sealed class FeedGrains : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        private readonly List<Guid> fed = [];

        public IReadOnlyList<Guid> Fed
        {
            get
            {
                lock (fed)
                {
                    return [.. fed];
                }
            }
        }

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No envelope call is expected.");

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery)
        {
            lock (fed)
            {
                fed.Add(instanceId);
            }

            return Task.CompletedTask;
        }
    }

    private static ServiceProvider Compose(Action<IServiceCollection> configure)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        services.WithoutNativeBootLoad();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<ObservationRedisConnection>();
        services.AddSingleton(new ObservationRedisConnection(Substitute.For<IConnectionMultiplexer>()));
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("composition-test"));
        configure(services);
        return services.BuildServiceProvider();
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = Environments.Production;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}

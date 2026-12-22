using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using ReeveWorkflow.EntityFrameworkCore;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class ClusterCompositionTests
{
    [Fact]
    public async Task Matter_bridge_always_composes_the_cluster_relays_and_the_live_state_forwarder()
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
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<ObservationRedisConnection>();
        services.AddSingleton(new ObservationRedisConnection(Substitute.For<IConnectionMultiplexer>()));
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        await using var provider = services.BuildServiceProvider();

        var relay = provider.GetRequiredService<IMatterBridgeLiveStateRelay>();
        var pressRelay = provider.GetRequiredService<IMatterBridgeButtonPressRelay>();
        var forwarderRegistered = services.Any(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(MatterBridgeLiveStateForwarder));
        relay.Should().BeOfType<MatterBridgeLiveStateRelay>();
        pressRelay.Should().BeOfType<MatterBridgeButtonPressRelay>();
        forwarderRegistered.Should().BeTrue();
    }

    [Fact]
    public async Task Explicit_setting_is_bound_and_shared_by_the_infrastructure_composition()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Workloads:ObservationReplication:Enabled"] = "true",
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
        await using var provider = services.BuildServiceProvider();

        var observationMode = provider.GetRequiredService<IObservationReplicationMode>();
        observationMode.Enabled.Should().BeTrue();
        var sessionFactory = (ObservationSessionFactory)provider.GetRequiredService<IObservationSessionFactory>();
        sessionFactory.ReplicationMode.Should().BeSameAs(observationMode);
        ((ObservationOptInResolver)provider.GetRequiredService<IObservationOptInResolver>())
            .ReplicationMode.Should().BeSameAs(observationMode);
        provider.GetRequiredService<ObservationReaderService>().ReplicationMode.Should().BeSameAs(observationMode);
        ((WorkloadObservationViews)provider.GetRequiredService<IWorkloadObservationViews>())
            .ReplicationMode.Should().BeSameAs(observationMode);
        provider.GetRequiredService<ObservationSweeper>().ReplicationMode.Should().BeSameAs(observationMode);
        provider.GetRequiredService<ObservationReplicationHealthCheck>().ReplicationMode.Should().BeSameAs(observationMode);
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

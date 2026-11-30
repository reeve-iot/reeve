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

public sealed class OwnershipCoordinationCompositionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matter_bridge_live_state_forwarder_is_composed_only_for_clustered_mode(bool clustered)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Coordination:Clustered"] = clustered.ToString().ToLowerInvariant(),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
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
        if (clustered)
        {
            relay.Should().BeOfType<MatterBridgeLiveStateRelay>();
            pressRelay.Should().BeOfType<MatterBridgeButtonPressRelay>();
            forwarderRegistered.Should().BeTrue();
        }
        else
        {
            relay.Should().BeOfType<LocalMatterBridgeLiveStateRelay>();
            pressRelay.Should().BeOfType<LocalMatterBridgeButtonPressRelay>();
            forwarderRegistered.Should().BeFalse();
        }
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
            ["Coordination:Clustered"] = "false",
            ["Workloads:ObservationReplication:Enabled"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterCapture(configuration);
        services.WithoutNativeBootLoad();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<ObservationRedisConnection>();
        services.AddSingleton(new ObservationRedisConnection(Substitute.For<IConnectionMultiplexer>()));
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        await using var provider = services.BuildServiceProvider();

        var mode = provider.GetRequiredService<IOwnershipCoordinationMode>();
        mode.IsClustered.Should().BeFalse();
        provider.GetRequiredService<IOwnershipCoordinationMode>().Should().BeSameAs(mode);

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

        var monitor = new CoordinationPeerMonitor(mode, Substitute.For<Reeve.Cluster.IClusterStatus>(),
            Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>(),
            Microsoft.Extensions.Options.Options.Create(new CoordinationOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CoordinationPeerMonitor>.Instance);
        var hostedFactories = services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationFactory is not null)
            .Select(descriptor => descriptor.ImplementationFactory!)
            .ToArray();
        hostedFactories.Should().Contain(factory => ResolvesMonitor(factory, monitor));
    }

    private static bool ResolvesMonitor(Func<IServiceProvider, object?> factory, CoordinationPeerMonitor monitor)
    {
        try
        {
            return ReferenceEquals(factory(new MonitorOnlyProvider(monitor)), monitor);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class MonitorOnlyProvider(CoordinationPeerMonitor monitor) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(CoordinationPeerMonitor)
            ? monitor
            : throw new InvalidOperationException("Unexpected hosted service dependency.");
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

using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class RemoteStartResyncCompositionTests
{
    [Fact]
    public async Task The_real_composition_lets_the_start_resync_observe_every_refresh_of_the_remote_instances()
    {
        await using var provider = Compose();

        var observers = provider.GetServices<IRemoteRefreshObserver>();

        observers.Should().ContainSingle(observer => observer is RemoteStartResync);
    }

    private static ServiceProvider Compose()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Coordination:Clustered"] = "true",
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
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("composition-test"));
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

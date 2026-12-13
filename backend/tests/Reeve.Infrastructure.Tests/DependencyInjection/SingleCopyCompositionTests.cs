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
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class SingleCopyCompositionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_real_composition_gives_a_pool_that_connects_a_single_copy_only_on_a_cluster(bool clustered)
    {
        await using var provider = Compose(clustered);

        var rule = provider.GetRequiredService<IPoolHostRule>();

        rule.SingleCopy("garage").Should().Be(clustered);
        rule.SingleCopy(PoolIds.Default).Should().BeFalse("the launched default pool is one process of one backend");
        var views = provider.GetRequiredService<IWorkloadObservationViews>().Should().BeOfType<WorkloadObservationViews>().Subject;
        views.SingleCopy(Guid.NewGuid()).Should().BeFalse("the view's question reaches the real manager, which knows no such instance");
    }

    private static ServiceProvider Compose(bool clustered)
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

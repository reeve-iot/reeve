using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using ReeveWorkflow.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class TriggerLanesCompositionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_runner_and_both_loops_resolve_over_one_set_of_lanes(bool clustered)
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
        services.RemoveAll<ITriggerSyncSource>();
        services.AddSingleton(TestTriggerSync.FixedSource());
        services.AddSingleton(Substitute.For<IWorkflowExecutionNotifier>());
        services.RemoveAll<IWorkflowEngine>();
        services.AddSingleton(Substitute.For<IWorkflowEngine>());
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<ObservationRedisConnection>();
        services.AddSingleton(new ObservationRedisConnection(Substitute.For<IConnectionMultiplexer>()));
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<TriggerSyncRunner>().Should().NotBeNull();
        provider.GetRequiredService<TriggerHostOwnedUnit>().Should().NotBeNull();
        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(FeedDrivenTriggerHostedService));
        ActivatorUtilities.CreateInstance<FeedDrivenTriggerHostedService>(provider).Should().NotBeNull();
        TriggerLanes.LaneOf("Cron").Should().Be(TriggerLane.Leader);
        TriggerLanes.LaneOf("StateChange").Should().Be(TriggerLane.Feed);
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

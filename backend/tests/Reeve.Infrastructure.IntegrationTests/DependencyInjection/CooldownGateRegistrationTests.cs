using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Cluster.Redis;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class CooldownGateRegistrationTests
{
    internal static ServiceProvider BuildProvider(
        bool clustered, IRedisClaims claims, IHostApplicationLifetime? lifetime = null) =>
        BuildServices(clustered, claims, lifetime).BuildServiceProvider();

    internal static ServiceCollection BuildServices(
        bool clustered, IRedisClaims claims, IHostApplicationLifetime? lifetime = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = clustered ? "true" : "false",
            ["Workflow:Engine:ReplicaId"] = "registration-test-replica",
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(lifetime ?? Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterCapture(configuration);
        services.AddSingleton(claims);
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());

        return services;
    }

    internal static IRedisClaims UnreachableRedis() =>
        new FakeRedisClaims { Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE") };

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public string EnvironmentName { get; set; } = Environments.Production;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }

    [Fact]
    public async Task ICooldownGate_resolves_to_the_cluster_gate_and_admits_when_redis_cannot_be_reached()
    {
        using var provider = BuildProvider(clustered: false, UnreachableRedis());

        var gate = provider.GetService<ICooldownGate>();
        gate.Should().BeOfType<ClusterCooldownGate>(
            "the cooldown gate must be registered as the cluster-claim one by AddInfrastructure");

        var key = CooldownKey.ForCameraDetection(Guid.NewGuid(), Guid.NewGuid(), "person", "driveway");
        (await gate!.TryClaimAsync(key, TimeSpan.FromSeconds(60), CancellationToken.None))
            .Should().BeTrue(
                "a claim store that cannot reach Redis must over-fire rather than silently stop the automation");
    }

    [Fact]
    public void The_same_gate_instance_serves_every_caller()
    {
        using var provider = BuildProvider(clustered: false, UnreachableRedis());

        provider.GetRequiredService<ICooldownGate>()
            .Should().BeSameAs(provider.GetRequiredService<ICooldownGate>(),
                "the warn-once latch is per-process state; a scoped registration would hand every fire a fresh "
                + "latch and turn the outage floor into a log flood");
    }

    [Fact]
    public async Task Plugin_repository_and_broadcaster_share_the_registered_install_gate()
    {
        await using var provider = BuildProvider(clustered: false, UnreachableRedis());
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
        var broadcaster = provider.GetRequiredService<PluginInstallBroadcaster>();

        repository.InstallGate.Should().BeSameAs(broadcaster.InstallGate,
            "the sweep must observe artifact writes tracked by the repository's install path");
    }

    [Fact]
    public void The_gate_is_not_the_fire_dedup_gate_wearing_another_name()
    {
        using var provider = BuildProvider(clustered: false, UnreachableRedis());

        provider.GetRequiredService<ICooldownGate>()
            .Should().NotBeSameAs(provider.GetRequiredService<ReeveWorkflow.Core.Execution.IWorkflowFireDedup>(),
                "the two primitives answer different questions and must not share a claim");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_registration_is_identical_on_every_topology(bool clustered)
    {
        using var provider = BuildProvider(clustered, UnreachableRedis());

        provider.GetRequiredService<ICooldownGate>().Should().BeOfType<ClusterCooldownGate>(
            "unlike the fire-dedup gate, the cooldown is not conditional on being a cluster — a "
            + "single-replica install wants its minimum interval enforced just as much");
    }
}

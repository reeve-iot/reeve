using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PluginUninstallWiringRegistrationTests
{
    private static ServiceCollection Registered()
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
        services.AddClusterCapture(configuration);
        services.WithoutNativeBootLoad();

        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());

        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton<Reeve.Infrastructure.BackendCluster.IBackendReplicas>(new FakeBackendReplicas("test-replica"));
        return services;
    }

    [Fact]
    public async Task The_artifact_deleter_uninstall_deletes_through_is_registered_and_is_the_repository_service()
    {
        Registered().Should().ContainSingle(d =>
            d.ServiceType == typeof(IPluginInstalledArtifactDeleter) && d.Lifetime == ServiceLifetime.Scoped);

        await using var provider = Registered().BuildServiceProvider();
        using var scope = provider.CreateScope();

        var deleter = scope.ServiceProvider.GetRequiredService<IPluginInstalledArtifactDeleter>();
        deleter.Should().BeSameAs(scope.ServiceProvider.GetRequiredService<PluginRepositoryService>(),
            "the deleter resolves this replica's own plugins root, so a second instance would answer for another one");
    }

    [Fact]
    public async Task The_peer_receiver_is_handed_the_registry_it_evicts_native_types_from()
    {
        await using var provider = Registered().BuildServiceProvider();

        var broadcaster = provider.GetRequiredService<PluginInstallBroadcaster>();

        var field = typeof(PluginInstallBroadcaster)
            .GetField("_pluginRegistry", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull("the receiver reads the native eviction lane from this field");

        field!.GetValue(broadcaster).Should().BeSameAs(provider.GetRequiredService<PluginRegistry>(),
            "an omitted argument leaves the peer's native unregister a silent no-op with the suite still green");
    }

    [Fact]
    public async Task The_holder_calls_resolve_with_their_lookup_reading_the_cluster_slots_the_host_adds()
    {
        var services = Registered();
        var slots = Substitute.For<IClusterSlots>();
        slots.ReadHoldersAsync("plugin-conn:t:0:r", Arg.Any<CancellationToken>())
            .Returns([new SlotHolder { Id = "h", ReplicaId = "replica-b", Epoch = 1 }]);
        services.AddSingleton(slots);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<PluginHolderCalls>().Should().NotBeNull();
        (await provider.GetRequiredService<IPluginLeaseHolderLookup>().FindHolderReplicaAsync("plugin-conn:t:0:r", CancellationToken.None))
            .Should().Be("replica-b");
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}

using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PluginArtifactStoreReconcileRegistrationTests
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
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());

        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton(Substitute.For<Reeve.Application.Bootstrap.ISafeModeState>());
        return services;
    }

    [Fact]
    public void The_repair_is_a_unit_kind_the_library_runs()
    {
        var services = Registered();

        services.Should().ContainSingle(descriptor =>
                descriptor.ImplementationInstance is ReeveUnitKind
                && ((ReeveUnitKind)descriptor.ImplementationInstance).Kind == PluginArtifactStoreOwnedUnit.Key
                && ((ReeveUnitKind)descriptor.ImplementationInstance).Unit == typeof(PluginArtifactStoreOwnedUnit),
            "the library places and runs what this collection registers as a kind, and nothing else runs the repair");
        services.Should().Contain(
            descriptor => descriptor.ServiceType == typeof(ReeveUnit<PluginArtifactStoreOwnedUnit>),
            "registering the kind with the library is what lets it resolve the unit host");
    }

    [Fact]
    public void The_trigger_host_baby_monitor_and_oauth_refresh_are_unit_kinds_the_library_runs()
    {
        var services = Registered();

        foreach (var (kind, unit) in new[]
        {
            (TriggerHostOwnedUnit.Key, typeof(TriggerHostOwnedUnit)),
            (BabyMonitorEvaluatorOwnedUnit.Key, typeof(BabyMonitorEvaluatorOwnedUnit)),
            (OAuthTokenRefreshOwnedUnit.Key, typeof(OAuthTokenRefreshOwnedUnit)),
        })
        {
            services.Should().ContainSingle(descriptor =>
                descriptor.ImplementationInstance is ReeveUnitKind
                && ((ReeveUnitKind)descriptor.ImplementationInstance).Kind == kind
                && ((ReeveUnitKind)descriptor.ImplementationInstance).Unit == unit, kind);
        }

        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ReeveUnit<TriggerHostOwnedUnit>));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ReeveUnit<BabyMonitorEvaluatorOwnedUnit>));
    }

    [Fact]
    public async Task The_repair_resolves_from_the_root_without_capturing_a_scoped_dependency()
    {
        await using var provider = Registered()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var act = () => provider.GetRequiredService<PluginArtifactStoreReconciler>();

        act.Should().NotThrow(
            "a scoped collaborator resolved into this singleton is a captive dependency, and the container "
            + "refuses it here rather than leaking one DbContext across every cycle");
    }

    [Fact]
    public async Task The_pool_service_is_constructible_from_a_scope_of_the_registered_container()
    {
        var services = Registered();
        services.AddClusterServices(services.BuildServiceProvider().GetRequiredService<IConfiguration>());
        services.AddSingleton(Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Plugins.Cluster.PluginTypeState>>());
        services.AddSingleton(Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>());
        services.WithoutNativeBootLoad();
        Reeve.Infrastructure.Plugins.Pools.ClusterStore.PoolClusterServiceCollectionExtensions.AddPoolClusterStore(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<Reeve.Application.Plugins.IPluginPoolService>();

        act.Should().NotThrow("the host builds its container with validation, and one missing constructor dependency stops it from starting");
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

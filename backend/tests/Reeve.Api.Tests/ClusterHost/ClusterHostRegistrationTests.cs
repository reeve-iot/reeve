using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Api.ClusterHost;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Cluster.Slots;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workflows.Reconciling;
using StackExchange.Redis;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class ClusterHostRegistrationTests
{
    private const string Database = "Host=db.invalid;Port=5432;Database=reeve;Username=reeve;Password=unused";

    private static ServiceProvider Compose(params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReeveClusterHost(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void A_host_with_only_a_replica_id_and_a_database_passes_the_librarys_validation()
    {
        using var provider = Compose(
            ("REPLICA_ID", "reeve-0"), ("ConnectionStrings:PrimaryDatabase", Database));

        var options = provider.GetRequiredService<IOptions<ClusterOptions>>().Value;

        options.ReplicaId.Should().Be("reeve-0");
    }

    [Fact]
    public void The_library_connects_with_the_pool_bounds_Reeve_puts_on_its_own_data_sources()
    {
        using var provider = Compose(
            ("REPLICA_ID", "r"),
            ("ConnectionStrings:PrimaryDatabase", Database),
            ("Database:Pool:MaxSize", "7"));

        var connection = new NpgsqlConnectionStringBuilder(
            provider.GetRequiredService<IOptions<ClusterOptions>>().Value.ConnectionString);

        connection.MaxPoolSize.Should().Be(7, "the budget that bounds Reeve's pools bounds the library's too");
        (connection.Host, connection.Database, connection.Password).Should().Be(("db.invalid", "reeve", "unused"));
        connection.ApplicationName.Should().StartWith("reeve-cluster", "its connections are told apart from the application's");
    }

    [Fact]
    public void The_workflow_replica_id_serves_when_the_environment_one_is_unset()
    {
        using var provider = Compose(
            ("Workflow:Engine:ReplicaId", "from-workflow"),
            ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId.Should().Be("from-workflow");
    }

    [Fact]
    public void A_concurrent_start_set_in_configuration_cannot_break_the_start_order()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "r",
            ["ConnectionStrings:PrimaryDatabase"] = Database,
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "redis.invalid:6379",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
        services.AddInfrastructure(configuration, new StubEnvironment());
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently.Should().BeFalse(
            "the Redis check comes before the join only while StartingAsync runs one service at a time");
    }

    [Fact]
    public async Task The_host_composition_resolves_the_mutex_provider()
    {
        await using var provider = Compose(
            ("REPLICA_ID", "r"), ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IClusterMutexProvider>().Should().BeOfType<ClusterMutexProvider>();
    }

    [Fact]
    public async Task A_mutex_timing_the_deadline_cannot_hold_is_refused_when_first_read()
    {
        await using var provider = Compose(
            ("REPLICA_ID", "r"), ("ConnectionStrings:PrimaryDatabase", Database), ("ClusterMutex:RenewInterval", "00:00:20"));

        var read = () => provider.GetRequiredService<IOptions<ClusterMutexOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage("*RenewInterval*");
    }

    [Fact]
    public void The_migration_runner_comes_from_the_same_options()
    {
        using var provider = Compose(
            ("REPLICA_ID", "reeve-0"), ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IClusterMigrationRunner>().Should().NotBeNull();
    }

    [Fact]
    public void The_options_refuse_a_missing_replica_id_when_first_read()
    {
        using var provider = Compose(("ConnectionStrings:PrimaryDatabase", Database));

        var read = () => provider.GetRequiredService<IOptions<ClusterOptions>>().Value;

        read.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }

    [Fact]
    public async Task The_migration_runner_refuses_a_missing_replica_id_before_it_connects()
    {
        using var provider = Compose(("ConnectionStrings:PrimaryDatabase", Database));

        var migrate = () => provider.GetRequiredService<IClusterMigrationRunner>().MigrateAsync();

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }

    private static readonly string DeclaredKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());

    private static IConfiguration ProductionConfiguration(bool trustedKeysManaged)
    {
        var settings = new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "composition-test",
            ["ConnectionStrings:PrimaryDatabase"] = Database,
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "redis.invalid:6379",
        };
        if (trustedKeysManaged) settings["Managed:TrustedKeys:Trusted:0:Key"] = DeclaredKey;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_production_composition_resolves_the_cluster_services_and_the_configuration_readers(bool trustedKeysManaged)
    {
        var configuration = ProductionConfiguration(trustedKeysManaged);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddReeveClusterHost(configuration);
        await using var provider = services.BuildServiceProvider();

        IClusterSlots? slots = null;
        object? cooldown = null;
        object? fireDedup = null;
        var resolution = Task.Run(() =>
        {
            slots = provider.GetRequiredService<IClusterSlots>();
            provider.GetRequiredService<IClusterStatus>();
            provider.GetRequiredService<Reeve.Application.Authentication.IOidcRefreshLease>();
            provider.GetRequiredService<IRedisClaims>();
            cooldown = provider.GetRequiredService<ICooldownGate>();
            fireDedup = provider.GetRequiredService<ReeveWorkflow.Core.Execution.IWorkflowFireDedup>();
            provider.GetRequiredService<IConfigView<AccessState>>();
            provider.GetRequiredService<ITriggerSyncSource>();
            provider.GetRequiredService<IConfigView<WorkflowState>>();
            provider.GetRequiredService<IConfigView<OidcConfig>>();
            provider.GetRequiredService<IFeatureConfig<OidcConfig>>();
            provider.GetRequiredService<IConfigView<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Security.EgressAllowlistSnapshot>>();
            provider.GetRequiredService<IFeatureConfig<HomeConfig>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Application.Plugins.TrustedKeysConfig>>();
            var trustedKeys = provider.GetRequiredService<IFeatureConfig<Reeve.Application.Plugins.TrustedKeysConfig>>();
            trustedKeys.IsManaged.Should().Be(trustedKeysManaged);
            provider.GetRequiredService<Reeve.Application.Plugins.ITrustedKeysSource>().Should().BeOfType(trustedKeysManaged
                ? typeof(Reeve.Infrastructure.Plugins.ManagedTrustedKeysSource)
                : typeof(Reeve.Infrastructure.Plugins.DatabaseTrustedKeysSource), "the source and the feature config are one switch");
            provider.GetRequiredService<IEnumerable<ReeveUnitKind>>().Select(kind => kind.Kind)
                .Should().Contain(Reeve.Infrastructure.Plugins.TrustedKeysRevalidationJob.Key);
            provider.GetRequiredService<IDeviceViewerSnapshotProvider>();
            return provider.GetServices<IConfigSnapshot>().Select(snapshot => snapshot.Group).ToArray();
        });
        var finished = await Task.WhenAny(resolution, Task.Delay(TimeSpan.FromSeconds(10)));

        finished.Should().BeSameAs(resolution, "a circular dependency never finishes resolving");
        (await resolution).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Enum.GetValues<ConfigGroup>());
        slots.Should().BeOfType<DeadlockRetryingClusterSlots>("every mutex acquire goes through the deadlock retry");
        cooldown.Should().BeOfType<Reeve.Infrastructure.Automations.Triggers.ClusterCooldownGate>("the host registers the Redis claims it is built on");
        fireDedup.Should().BeOfType<Reeve.Infrastructure.Automations.Seams.ReeveWorkflowFireDedup>();
    }

    [Fact]
    public async Task The_production_composition_resolves_every_registration_without_a_circular_dependency()
    {
        var configuration = ProductionConfiguration(trustedKeysManaged: false);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        services.AddReeveClusterHost(configuration);
        var singletons = services
            .Where(d => d.Lifetime == ServiceLifetime.Singleton && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        var scoped = services
            .Where(d => d.Lifetime == ServiceLifetime.Scoped && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        await using var provider = services.BuildServiceProvider();

        var resolution = Task.Run(() =>
        {
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceManager>();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>();
            provider.GetServices<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>().ToArray();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstanceManager>().IsSingleCopy(Guid.NewGuid()).Should().BeFalse();
            var circular = new List<string>();
            foreach (var type in singletons)
            {
                Resolve(provider, type, circular);
            }

            using var scope = provider.CreateScope();
            foreach (var type in scoped)
            {
                Resolve(scope.ServiceProvider, type, circular);
            }

            Resolve(provider, typeof(IEnumerable<Microsoft.Extensions.Hosting.IHostedService>), circular);
            return circular;
        });

        var circular = await resolution.WaitAsync(TimeSpan.FromSeconds(60));

        circular.Should().BeEmpty("the host builds this graph at boot");
    }

    [Fact]
    public async Task The_limit_the_library_enforces_on_a_relay_request_is_the_limit_the_size_check_uses()
    {
        var configuration = ProductionConfiguration(trustedKeysManaged: false);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        services.AddReeveClusterHost(configuration);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value.AskMaxPayloadBytes
            .Should().Be(provider.GetRequiredService<IReplicaRequestRelay>().MaxPayloadBytes);
    }

    private static void Resolve(IServiceProvider provider, Type type, List<string> circular)
    {
        try
        {
            provider.GetService(type);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("circular dependency", StringComparison.Ordinal))
        {
            circular.Add($"{type.FullName}: {exception.Message}");
        }
        catch (Exception)
        {
        }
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

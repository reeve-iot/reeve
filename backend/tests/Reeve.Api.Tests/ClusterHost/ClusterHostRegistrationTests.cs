using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Reeve.Api.ClusterHost;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Cluster.Slots;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workflows.Reconciling;
using StackExchange.Redis;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class ClusterHostRegistrationTests
{
    private const string Database = "Host=db.invalid;Port=5432;Database=reeve;Username=reeve;Password=unused";

    private static ServiceProvider Compose(bool migrateOnly, params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Un_managing_snapshots_is_registered_in_a_serving_host_and_never_in_the_migrate_only_job(bool migrateOnly, bool registered)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReeveClusterHost(new ConfigurationBuilder().Build(), new StartupWatchdog(new FakeTimeProvider()), migrateOnly);

        services.Any(item => item.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && item.ImplementationType == typeof(Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotUnmanageService)).Should().Be(registered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_host_with_only_a_replica_id_and_a_database_passes_the_librarys_validation(bool migrateOnly)
    {
        using var provider = Compose(
            migrateOnly, ("REPLICA_ID", "reeve-migrate"), ("ConnectionStrings:PrimaryDatabase", Database));

        var options = provider.GetRequiredService<IOptions<ClusterOptions>>().Value;

        options.ReplicaId.Should().Be("reeve-migrate");
    }

    [Fact]
    public void The_library_connects_with_the_pool_bounds_Reeve_puts_on_its_own_data_sources()
    {
        using var provider = Compose(
            migrateOnly: false,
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
            migrateOnly: true,
            ("Workflow:Engine:ReplicaId", "from-workflow"),
            ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId.Should().Be("from-workflow");
    }

    [Fact]
    public void The_safe_mode_capability_is_advertised_before_the_library_joins()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);

        var started = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType?.Name).ToList();

        started.Should().Contain("MembershipDriver");
        started.IndexOf(nameof(SafeModeCapabilityAdvertiser)).Should().BeInRange(0, started.IndexOf("MembershipDriver") - 1,
            "hosted services start in registration order, and the join carries the set the advertiser has made by then");
    }

    [Fact]
    public void The_redis_startup_wait_runs_while_the_watchdog_is_paused()
    {
        var services = new ServiceCollection();
        services.AddReeveClusterHost(new ConfigurationBuilder().Build(), new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);

        var started = services.Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType ?? d.ImplementationInstance?.GetType() ?? d.ImplementationFactory?.Method.ReturnType)
            .ToList();

        started.Should().ContainInOrder(
            [typeof(PauseStartupWatchdog), typeof(RedisStartupValidator), typeof(ResumeStartupWatchdog)],
            "lifecycle services start in registration order, and waiting for Redis must not spend the start-up budget");
    }

    [Fact]
    public void A_concurrent_start_set_in_configuration_cannot_break_the_watchdog_pause()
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
            "the pause brackets the Redis wait and the join only while StartingAsync runs one service at a time");
    }

    [Fact]
    public async Task The_host_composition_resolves_the_mutex_provider()
    {
        await using var provider = Compose(
            migrateOnly: false, ("REPLICA_ID", "r"), ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IClusterMutexProvider>().Should().BeOfType<ClusterMutexProvider>();
    }

    [Fact]
    public async Task A_mutex_timing_the_deadline_cannot_hold_is_refused_when_first_read()
    {
        await using var provider = Compose(
            migrateOnly: false, ("REPLICA_ID", "r"), ("ConnectionStrings:PrimaryDatabase", Database), ("ClusterMutex:RenewInterval", "00:00:20"));

        var read = () => provider.GetRequiredService<IOptions<ClusterMutexOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage("*RenewInterval*");
    }

    [Fact]
    public async Task A_status_report_interval_a_section_would_outlive_is_refused_when_first_read()
    {
        await using var provider = Compose(
            migrateOnly: false, ("REPLICA_ID", "r"), ("ConnectionStrings:PrimaryDatabase", Database), ("Cluster:StatusReportInterval", "00:00:30"));

        var read = () => provider.GetRequiredService<IOptions<Reeve.Cluster.ClusterOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage("*StatusReportInterval*");
    }

    [Fact]
    public void A_migration_only_run_has_no_redis_claims()
    {
        using var provider = Compose(
            migrateOnly: true, ("REPLICA_ID", "reeve-migrate"), ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetService<IRedisClaims>().Should().BeNull("a migration-only run has no Redis");
    }

    [Fact]
    public void A_migration_only_run_reads_every_database_backed_feature_without_the_cluster()
    {
        using var provider = Compose(
            migrateOnly: true, ("REPLICA_ID", "reeve-migrate"), ("ConnectionStrings:PrimaryDatabase", Database));

        var managed = new[]
        {
            provider.GetRequiredService<IFeatureConfig<IndexesConfig>>().IsManaged,
            provider.GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>().IsManaged,
            provider.GetRequiredService<IFeatureConfig<ObjectStorageConfig>>().IsManaged,
            provider.GetRequiredService<IFeatureConfig<HomeConfig>>().IsManaged,
            provider.GetRequiredService<IFeatureConfig<OidcConfig>>().IsManaged,
            provider.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Plugins.Pools.PoolsConfig>>().IsManaged,
        };

        managed.Should().NotBeEmpty().And.OnlyContain(isManaged => !isManaged);
    }

    [Fact]
    public void A_declared_pools_section_makes_the_pools_feature_managed_and_its_absence_leaves_it_to_the_tables()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "reeve-migrate",
            ["ConnectionStrings:PrimaryDatabase"] = Database,
            ["Managed:Pools:Pools:0:Id"] = "garage",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IKnownSecretRegistry>());
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: true);
        using var declared = services.BuildServiceProvider();
        using var absent = Compose(
            migrateOnly: true, ("REPLICA_ID", "reeve-migrate"), ("ConnectionStrings:PrimaryDatabase", Database));

        declared.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Plugins.Pools.PoolsConfig>>().IsManaged.Should().BeTrue();
        declared.GetRequiredService<IManagedFeatures>().Keys.Should().Contain(FeatureKeys.PluginPools);
        absent.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Plugins.Pools.PoolsConfig>>().IsManaged.Should().BeFalse();
        absent.GetRequiredService<IManagedFeatures>().Keys.Should().NotContain(FeatureKeys.PluginPools);
    }

    [Fact]
    public void The_migration_runner_comes_from_the_same_options()
    {
        using var provider = Compose(
            migrateOnly: true, ("REPLICA_ID", "reeve-migrate"), ("ConnectionStrings:PrimaryDatabase", Database));

        provider.GetRequiredService<IClusterMigrationRunner>().Should().NotBeNull();
    }

    [Fact]
    public void The_options_refuse_a_missing_replica_id_when_first_read()
    {
        using var provider = Compose(migrateOnly: false, ("ConnectionStrings:PrimaryDatabase", Database));

        var read = () => provider.GetRequiredService<IOptions<ClusterOptions>>().Value;

        read.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }

    [Fact]
    public async Task The_migration_runner_refuses_a_missing_replica_id_before_it_connects()
    {
        using var provider = Compose(migrateOnly: true, ("ConnectionStrings:PrimaryDatabase", Database));

        var migrate = () => provider.GetRequiredService<IClusterMigrationRunner>().MigrateAsync();

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }

    private static readonly string DeclaredKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());

    private static IConfiguration ProductionConfiguration(bool trustedKeysManaged, bool clustered = false)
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
        if (clustered) settings["Coordination:Clustered"] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_production_composition_resolves_the_reconcilers_and_their_readers(bool trustedKeysManaged)
    {
        var configuration = ProductionConfiguration(trustedKeysManaged);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);
        await using var provider = services.BuildServiceProvider();

        IClusterSlots? slots = null;
        object? cooldown = null;
        object? fireDedup = null;
        var resolution = Task.Run(() =>
        {
            var reconcilers = provider.GetRequiredService<IEnumerable<IReconciler>>().Select(r => r.AggregateType).ToArray();
            provider.GetRequiredService<IClusterGenerations>();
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
            return reconcilers;
        });
        var finished = await Task.WhenAny(resolution, Task.Delay(TimeSpan.FromSeconds(10)));

        finished.Should().BeSameAs(resolution, "a reconciler that reaches the generations never finishes resolving");
        (await resolution).Should().Equal(
            ["plugin_type", "plugin_instance", "plugin_grant", "plugin_pool", "plugin_pool_assignment", "device", "access", "helper", "automation", "workflow", "utility_meter", "egress", "home", "indexes", "oidc", "object-storage", "media_plane", "workload_settings", "matter_bridge", "applied_snapshot"],
            "access follows device so the ownership index stamp window stays short");
        slots.Should().BeOfType<DeadlockRetryingClusterSlots>("every mutex acquire goes through the deadlock retry");
        cooldown.Should().BeOfType<Reeve.Infrastructure.Automations.Triggers.ClusterCooldownGate>("the host registers the Redis claims it is built on");
        fireDedup.Should().BeOfType<Reeve.Infrastructure.Automations.Seams.ReeveWorkflowFireDedup>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_production_composition_resolves_every_registration_without_a_circular_dependency(bool clustered)
    {
        var configuration = ProductionConfiguration(trustedKeysManaged: false, clustered);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("composition-test"));
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);
        var singletons = services
            .Where(d => d.Lifetime == ServiceLifetime.Singleton && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        var scoped = services
            .Where(d => d.Lifetime == ServiceLifetime.Scoped && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        await using var provider = services.BuildServiceProvider();

        var resolution = Task.Run(() =>
        {
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>();
            provider.GetRequiredService<Reeve.Application.ReplicaStatus.IPoolHostTable>();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceManager>();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>();
            provider.GetServices<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>().ToArray().Should().NotBeEmpty("every endpoint set of the pool host is built, the workload one with the pool host rule and the registry");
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
        var configuration = ProductionConfiguration(trustedKeysManaged: false, clustered: true);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("composition-test"));
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolving_the_reconcilers_never_builds_the_feature_config(bool trustedKeysManaged)
    {
        var configuration = ProductionConfiguration(trustedKeysManaged);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly: false);
        var built = new List<Type>();
        foreach (var descriptor in services.Where(d => d.ServiceType.IsGenericType
                     && d.ServiceType.GetGenericTypeDefinition() == typeof(IFeatureConfig<>)).ToList())
        {
            var original = descriptor.ImplementationFactory!;
            services.Remove(descriptor);
            services.Insert(0, ServiceDescriptor.Describe(descriptor.ServiceType, sp =>
            {
                built.Add(descriptor.ServiceType);
                return original(sp);
            }, descriptor.Lifetime));
        }
        await using var provider = services.BuildServiceProvider();

        await Task.Run(() => provider.GetRequiredService<IEnumerable<IReconciler>>().Select(r => r.AggregateType).ToArray());

        built.Should().BeEmpty("a reconciler sits on IConfigView, and the feature config is the request-side reader");
        provider.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Security.EgressAllowlistSnapshot>>();
        provider.GetRequiredService<IFeatureConfig<Reeve.Application.Plugins.TrustedKeysConfig>>();
        built.Should().HaveCount(2, "the recorder sees each feature config being built");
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

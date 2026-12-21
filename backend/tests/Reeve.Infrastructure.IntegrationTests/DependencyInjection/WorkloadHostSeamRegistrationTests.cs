using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Xunit;

using Reeve.Workloads.Domain;
using Reeve.Tests.Shared;
namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkloadHostSeamRegistrationTests
{
    private static IConfiguration Configuration()
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }).Build();

    private static ServiceCollection BaseServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services;
    }

    private static ServiceProvider BuildProvider()
    {
        var services = BaseServices();
        var configuration = Configuration();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(NSubstitute.Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class StubCurrentUser : ICurrentUserAccessor
    {
        public Guid? UserId => Guid.Empty;
        public System.Security.Claims.ClaimsPrincipal? Principal => null;
    }

    [Fact]
    public void The_device_group_source_seam_resolves_to_the_host_inventory_adapter()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var source = scope.ServiceProvider.GetRequiredService<IWorkloadDeviceGroupSource>();

        source.Should().BeOfType<NodeHardwareInventoryDeviceGroupSource>();
    }

    [Fact]
    public async Task The_alert_delivery_dispatcher_resolves_with_every_port_it_reads_through()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var dispatcher = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Alerts.Delivery.AlertDeliveryDispatcher>();

        dispatcher.Should().NotBeNull();
    }

    [Fact]
    public void The_audit_seam_resolves_to_the_adapter_onto_Reeve_s_audit_log()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var sink = scope.ServiceProvider.GetRequiredService<IWorkloadAuditSink>();

        sink.Should().BeOfType<WorkloadAuditSink>();
    }

    [Fact]
    public async Task The_cross_replica_seams_resolve_to_the_forwards_onto_Reeve_s_own_bus_census_and_locks()
    {
        var services = BaseServices();
        services.AddSingleton<IConfiguration>(Configuration());
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();

        Implementations<IWorkloadClusterBus>(services).Should().Equal(
            typeof(InProcessWorkloadClusterBus), typeof(WorkloadClusterBus));
        Implementations<IWorkloadLockProvider>(services).Should().Equal(
            typeof(InProcessWorkloadLockProvider), typeof(WorkloadLockProvider));

        Implementations<IWorkloadLeaderElection>(services)[^1].Should().Be<WorkloadLeaderElection>();
        Implementations<IWorkloadLeaderElection>(services).Should().NotContain(
            typeof(Reeve.Workloads.EntityFrameworkCore.PostgreSql.PostgreSqlAdvisoryLockLeaderElection));

        services.Should().ContainSingle(d => d.ServiceType == typeof(IPluginRollCensus));
        await using var provider = BuildProvider();
        provider.GetRequiredService<IPluginRollCensus>().Should().BeOfType<PluginRollCensus>();
    }

    private static IReadOnlyList<Type?> Implementations<TPort>(IServiceCollection services)
        => services.Where(d => d.ServiceType == typeof(TPort)).Select(d => d.ImplementationType).ToList();

    [Fact]
    public void The_reload_guard_seam_resolves_to_the_one_that_fences_workload_sessions()
    {
        using var provider = BuildProvider();

        provider.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginReloadGuard>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionReloadGuard>();
    }

    [Fact]
    public async Task The_plugin_manager_the_container_builds_actually_holds_the_reload_guard()
    {
        await using var provider = BuildProvider();
        var manager = provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceManager>();

        var captured = typeof(Reeve.Infrastructure.Plugins.PluginInstanceManager)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Where(f => f.FieldType == typeof(Reeve.Infrastructure.Plugins.IPluginReloadGuard))
            .Select(f => f.GetValue(manager))
            .ToList();

        captured.Should().ContainSingle()
            .Which.Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionReloadGuard>();
    }

    [Fact]
    public void The_evacuator_is_the_very_registry_the_sessions_live_in()
    {
        using var provider = BuildProvider();

        provider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadLocalSessionEvacuator>()
            .Should().BeSameAs(provider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>());
    }

    [Fact]
    public void The_credential_seam_resolves_to_the_narrowing_over_the_token_service()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadCredentialPort>()
            .Should().BeOfType<WorkloadCredentialPort>();
    }


    [Fact]
    public void The_singleton_manual_provider_can_still_be_built_from_the_root()
    {
        var configuration = Configuration();
        var services = BaseServices();
        services.AddSingleton(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(configuration);
        using var provider = services.BuildServiceProvider(
            new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = true });

        provider.GetServices<Reeve.Workloads.Abstractions.Providers.IWorkloadProvider>()
            .Should().NotBeEmpty();
    }

    [Fact]
    public void The_roll_claim_port_resolves_from_the_root_to_the_postgres_statements()
    {
        var configuration = Configuration();
        var services = BaseServices();
        services.AddSingleton(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(configuration);
        using var provider = services.BuildServiceProvider(
            new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = true });

        provider.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollTurns>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.PluginRoll.PostgresPluginRollTurns>();
    }

    [Fact]
    public async Task The_turn_runner_resolves_from_the_root_beside_the_broadcaster_it_turns_under()
    {
        var configuration = Configuration();
        var services = BaseServices();
        services.AddSingleton(configuration);
        services.AddSingleton(NSubstitute.Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(configuration);
        await using var provider = services.BuildServiceProvider(
            new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = true });

        provider.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRunner>().Should().NotBeNull();
        provider.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnsInFlight>()
            .Should().BeSameAs(provider.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnsInFlight>());
        provider.GetRequiredService<PluginRollLocalTurnQueue>()
            .Should().BeSameAs(provider.GetRequiredService<PluginRollLocalTurnQueue>());
    }

    [Fact]
    public void The_drain_stops_before_the_broadcaster_and_the_bus()
    {
        var services = BaseServices();
        services.AddSingleton<IConfiguration>(Configuration());
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();
        hosted.Should().ContainSingle(t => t == typeof(PluginRollTurnDrain));
        hosted.IndexOf(typeof(PluginRollTurnDrain)).Should()
            .BeGreaterThan(hosted.IndexOf(typeof(Reeve.Infrastructure.Plugins.PluginInstallBroadcasterLifetime)))
            .And.BeGreaterThan(hosted.IndexOf(typeof(Reeve.Infrastructure.Cluster.RedisClusterBusLifetime)));
        hosted.Should().Contain(typeof(Reeve.Infrastructure.Plugins.PluginInstallBroadcasterLifetime))
            .And.Contain(typeof(Reeve.Infrastructure.Cluster.RedisClusterBusLifetime));
    }

    [Fact]
    public void The_session_seams_resolve_to_Reeve_s_own_presence_seams()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetServices<IWorkloadHealthContributor>()
            .Should().ContainSingle().Which
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.Observation.PresenceHealthContributor>();
        scope.ServiceProvider.GetServices<Reeve.Workloads.Core.HealthGate.IRolloutCertifier>()
            .Should().ContainSingle().Which
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.Observation.PresenceRolloutCertifier>();
        scope.ServiceProvider.GetRequiredService<IWorkloadExternalLiveness>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.Observation.PresenceExternalLiveness>();
        scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.Update.IObservedWorkloadVersionReader>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Gateway.Observation.PresenceObservedVersionReader>();
    }

    [Fact]
    public async Task The_manifest_assemblies_all_resolve_to_the_library_over_Reeve_s_two_reads()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadGroupManifestSource>()
            .Should().BeOfType<Reeve.Infrastructure.Applications.RoutedWorkloadGroupManifestSource>();
        scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadHostBootstrapSource>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.HostBootstrap.ReeveWorkloadHostBootstrapSource>();

        foreach (var port in new[]
        {
            typeof(Reeve.Workloads.Abstractions.IWorkloadDeploymentContextSource),
            typeof(Reeve.Workloads.Abstractions.IWorkloadReconcileInputsProvider),
        })
        {
            scope.ServiceProvider.GetRequiredService(port)
                .GetType().Assembly.GetName().Name.Should().StartWith("Reeve.Workloads", port.Name);
        }
    }

    [Fact]
    public void The_clock_seam_resolves_to_the_library_default_over_Reeve_s_TimeProvider()
    {
        using var provider = BuildProvider();

        provider.GetRequiredService<IWorkloadClock>().Should().BeOfType<SystemWorkloadClock>();
        provider.GetRequiredService<IWorkloadClock>().UtcNow.Should().BeCloseTo(
            provider.GetRequiredService<ISystemClock>().UtcNow, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void The_actor_seam_falls_back_to_the_no_op_when_the_host_supplies_no_request_context()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadActorAccessor>()
            .Should().BeOfType<NoWorkloadActorAccessor>();
    }

    [Fact]
    public void And_resolves_to_the_adapter_when_the_host_did_supply_one()
    {
        var services = BaseServices();
        services.AddScoped<ICurrentUserAccessor, StubCurrentUser>();
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(Configuration());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadActorAccessor>()
            .Should().BeOfType<WorkloadActorAccessor>();
    }

    [Fact]
    public void And_resolves_to_the_adapter_when_the_host_supplied_one_AFTER_AddInfrastructure()
    {
        var services = BaseServices();
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(Configuration());
        services.AddScoped<ICurrentUserAccessor, StubCurrentUser>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadActorAccessor>()
            .Should().BeOfType<WorkloadActorAccessor>();
    }

    [Fact]
    public void The_shipped_no_op_actor_accessor_attributes_to_nobody()
    {
        new NoWorkloadActorAccessor().ActorUserId.Should().BeNull();
    }

    [Fact]
    public async Task The_shipped_no_op_audit_sink_accepts_an_entry_and_does_nothing_with_it()
    {
        var write = async () => await new NoWorkloadAuditSink().WriteAsync(
            new WorkloadAuditEntry(null, "workloads.test", "workload-instance"), CancellationToken.None);

        await write.Should().NotThrowAsync(
            "every call site writes unconditionally, so a throwing no-op would take down the operation "
            + "it is only supposed to be silent about");
    }

    [Fact]
    public async Task The_shipped_no_op_source_sights_nothing_so_no_slot_resolves_a_group_id()
    {
        var groupIds = await new NoWorkloadDeviceGroupSource()
            .FindDeviceGroupIdsAsync("/dev/dri/renderD128", CancellationToken.None);

        groupIds.Should().BeEmpty();
    }

    [Fact]
    public void The_permit_gate_resolves_reeves_protocol_contributor()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Workloads.Update.IDeploymentPermitContributor>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Update.ProtocolDeploymentPermitContributor>();
    }

    [Fact]
    public async Task The_diagnostics_seams_resolve_to_reeves_repairs_surface()
    {
        await using var provider = BuildProvider();

        var sinkFactory = provider.GetRequiredService<IWorkloadDiagnosticsSinkFactory>();
        sinkFactory.Should().BeOfType<WorkloadDiagnosticsSinkFactory>();
        sinkFactory.Should().BeSameAs(provider.GetRequiredService<Reeve.Application.Alerts.IPluginRollAlertClearer>());
        provider.GetRequiredService<IWorkloadDiagnosticsAnnouncer>()
            .Should().BeOfType<WorkloadDiagnosticsAnnouncer>();
    }

    [Fact]
    public async Task The_shipped_no_op_diagnostics_seams_swallow_every_condition()
    {
        var diagnostic = new WorkloadDiagnostic
        {
            Code = "workloads.test",
            Severity = WorkloadDiagnosticSeverity.Warning,
            Message = "nobody is listening",
        };
        var factory = new NoWorkloadDiagnosticsSinkFactory();

        factory.Create(Guid.NewGuid()).Should().NotBeNull(
            "the machinery calls Create per instance and never null-checks the result");

        var swallow = async () =>
        {
            var sink = factory.Create(Guid.NewGuid());
            await sink.RaiseAsync(diagnostic);
            await sink.ClearAsync(diagnostic.Code);
            factory.Prune([]);
            await new NoWorkloadDiagnosticsAnnouncer().AnnounceAsync(diagnostic);
        };

        await swallow.Should().NotThrowAsync(
            "a host with no diagnostics surface registers these on every path that raises one");
    }

    [Fact]
    public async Task An_update_ends_in_the_plugin_roll_before_the_commit_of_parameters_and_only_those_two_are_irreversible()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var pipeline = scope.ServiceProvider.GetRequiredService<Pipeline<WorkloadUpdateStageContext>>();

        pipeline.Order.Should().Equal(
            [.. WorkloadUpdateStages.Core.Where(id => id != WorkloadUpdateStages.CommitParams),
                PluginRollStage.StageId, WorkloadUpdateStages.CommitParams]);
        pipeline.Order.Where(id => !pipeline.Find(id)!.Reversibility.IsReversible)
            .Should().Equal(PluginRollStage.StageId, WorkloadUpdateStages.CommitParams);
    }

    [Fact]
    public void A_replica_acks_what_its_started_plugins_run_and_announces_it_after_they_start()
    {
        var services = BaseServices();
        services.AddSingleton<IConfiguration>(Configuration());
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();
        hosted.Should().ContainSingle(t => t == typeof(ModuleSwapBootAnnouncer));
        hosted.IndexOf(typeof(ModuleSwapBootAnnouncer)).Should()
            .BeGreaterThan(hosted.IndexOf(typeof(Reeve.Infrastructure.Plugins.PluginHostedService)));
        services.Should().ContainSingle(d => d.ServiceType == typeof(Reeve.Infrastructure.Plugins.Runtime.IPluginRuntimeState));
    }

    [Fact]
    public void The_settings_seam_resolves_to_the_managed_composite_as_one_singleton()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsSource>()
            .Should().BeOfType<Reeve.Infrastructure.Workloads.Managed.ManagedWorkloadSettingsSource>()
            .And.BeSameAs(provider.GetRequiredService<IWorkloadOrchestratorSettingsSource>());
    }

    [Fact]
    public void The_settings_and_the_secret_read_still_come_off_ONE_instance_per_scope()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsService>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSecretReader>());
    }

    [Fact]
    public void The_ports_Reeve_leaves_to_the_library_are_exactly_the_ones_reviewed_here()
    {
        Report().OnLibraryDefaults.Select(port => port.Name).Should().BeEquivalentTo(
        [
            nameof(IWorkloadClock),

            nameof(IWorkloadInstallationIdentity),

            nameof(IWorkloadOrchestratorSettingsService),
            nameof(IWorkloadOrchestratorSecretReader),

            nameof(IWorkloadsSchemaMigrator),
        ]);
    }

    [Fact]
    public void Every_other_port_the_library_defaults_still_resolves_to_Reeve_s_own()
    {
        var services = BaseServices();
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        var report = Report(services);

        foreach (var port in report.Defaulted.Except(report.OnLibraryDefaults))
        {
            var winner = services.Last(d => d.ServiceType == port);
            var implementation = winner.ImplementationType ?? winner.ImplementationInstance?.GetType();

            implementation?.Assembly.GetName().Name.Should().NotStartWith(
                "Reeve.Workloads", $"{port.Name} is answered by Reeve, not by the default the library ships");
        }
    }

    private static Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsReport Report(
        IServiceCollection? services = null)
    {
        if (services is null)
        {
            services = BaseServices();
            services.AddInfrastructure(Configuration(), new StubEnvironment());
            services.AddPermissivePluginGenerationGuard();
            services.WithFixedBackendSilos();
        }

        return (Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsReport)services
            .Single(d => d.ServiceType == typeof(Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsReport))
            .ImplementationInstance!;
    }

    [Fact]
    public async Task Boot_names_the_ports_Reeve_leaves_to_the_library()
    {
        var services = BaseServices();
        services.AddInfrastructure(Configuration(), new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();

        services.Should().Contain(
            d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                 && d.ImplementationType == typeof(Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsLogger),
            "a captured list that nothing logs is the silence this seam was added to break");

        var log = new CapturingLogger();
        await new Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsLogger(
            Report(services), log).StartAsync(CancellationToken.None);

        var named = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).ToList();
        named.Should().HaveCount(Report(services).OnLibraryDefaults.Count);
        named.Should().Contain(e => e.Message.Contains(nameof(IWorkloadClock), StringComparison.Ordinal));
        named.Should().Contain(e => e.Message.Contains(nameof(IWorkloadInstallationIdentity), StringComparison.Ordinal));
    }

    [Fact]
    public void The_observation_store_resolves_on_a_connection_of_its_own_created_only_when_used()
    {
        using var provider = BuildProvider();

        var store = provider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>();

        store.Should().BeSameAs(provider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>());
        provider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationRedisConnection>()
            .IsConnectionCreated.Should().BeFalse();
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsLogger>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}

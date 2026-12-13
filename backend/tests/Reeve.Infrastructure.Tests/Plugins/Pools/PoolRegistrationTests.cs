using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Infrastructure.Tests.DependencyInjection;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolRegistrationTests
{
    private const string WiredTypeId = "wired-type";
    private const string WiredAssemblyPath = "/plugins/wired/Wired.dll";

    [Fact]
    public void The_pool_process_launcher_and_the_supervisor_are_built_from_the_real_registration()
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
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IPoolProcessLauncher>().Should().BeOfType<DotnetPoolProcessLauncher>();
        provider.GetRequiredService<DefaultPoolSupervisor>().Should().NotBeNull();
    }

    [Fact]
    public void A_heartbeat_whose_grace_does_not_outlast_the_mutex_validity_stops_the_host_and_names_the_three_keys()
    {
        using var provider = BuildLeaseProvider(settings: new Dictionary<string, string?> { ["Plugins:Pools:HeartbeatSeconds"] = "4" });

        var read = () => provider.GetRequiredService<IOptions<ClusterMutexOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should()
            .Contain("Plugins:Pools:HeartbeatSeconds").And.Contain("ClusterMutex:TimeToLive").And.Contain("Cluster:SafetyMargin");
    }

    [Fact]
    public void The_lease_endpoints_and_the_lease_cleanup_are_built_from_the_real_registration()
    {
        using var provider = BuildLeaseProvider();

        provider.GetServices<IPoolHostEndpoints>().Should().ContainSingle(endpoints => endpoints is LeaseHostEndpoints);
        provider.GetServices<IPooledBindingCleanup>().Should().ContainSingle(cleanup => cleanup is PooledLeases);
        provider.GetRequiredService<PooledBindings>().Should().NotBeNull();
    }

    [Fact]
    public async Task The_file_offers_the_file_lists_and_the_assembly_hashes_are_built_from_the_real_registration_and_share_one_hash_cache()
    {
        var directory = Directory.CreateTempSubdirectory("pool-registration-files-").FullName;
        try
        {
            await using var provider = BuildLeaseProvider();
            var entry = Path.Combine(directory, "Acme.dll");
            File.WriteAllText(entry, "first");
            var written = File.GetLastWriteTimeUtc(entry);

            provider.GetRequiredService<IPoolFileOffers>().Should().BeSameAs(provider.GetRequiredService<PoolFileOffers>());
            provider.GetServices<IPoolHostEndpoints>().Should().ContainSingle(endpoints => endpoints is PluginFilesHostEndpoints);
            var hashed = await provider.GetRequiredService<PluginAssemblyHashes>().OfAsync(entry, CancellationToken.None);
            File.WriteAllText(entry, "other");
            File.SetLastWriteTimeUtc(entry, written);
            var listed = await provider.GetRequiredService<IPluginFileLists>().OfAsync(entry, CancellationToken.None);

            listed.Files.Should().ContainSingle().Which.Sha256.Should().Be(hashed);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task The_alert_bus_and_the_pooled_parts_boot_are_built_from_the_real_registration_with_a_pool_host()
    {
        await using var provider = BuildLeaseProvider(hostPath: typeof(PoolRegistrationTests).Assembly.Location);

        provider.GetRequiredService<ISystemAlertBus>().Should().BeOfType<SystemAlertBus>();
        provider.GetRequiredService<IPooledPartsBoot>().Should().BeOfType<PooledPartsRegistrar>();
    }

    [Fact]
    public async Task The_type_forward_host_the_sender_and_the_relay_handler_are_built_from_the_real_registration()
    {
        await using var provider = BuildClusterProvider();

        provider.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardHost>().Should().NotBeNull();
        provider.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolTypeForward>()
            .Should().BeOfType<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardSender>();
        ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardRelayHandler>(provider).Should().NotBeNull();
        provider.GetServices<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolTypeOperation>().Select(operation => operation.Name)
            .Should().Contain(Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardOperations.BlockExecute)
            .And.Contain(Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardOperations.AlertDeliver)
            .And.Contain(Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardOperations.PoolAssign);
        provider.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>().Should().BeSameAs(provider.GetRequiredService<SystemAlertBus>());
        provider.GetRequiredService<IPooledAlertSubscribers>().Should().BeOfType<PooledAlertSubscribers>();
        provider.GetRequiredService<PooledBlockRuntime>().Forwarding.Should().NotBeNull();
    }

    [Fact]
    public async Task The_workflow_block_facade_scope_is_built_from_the_real_registration_with_the_pool_runtime()
    {
        await using var provider = BuildLeaseProvider();
        await using var run = provider.CreateAsyncScope();

        var facadeScope = run.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Automations.Seams.WorkflowBlockFacadeScope>();

        facadeScope.Runtime.Scopes.Should().BeOfType<PooledScopes>();
        facadeScope.Runtime.Bindings.Should().BeSameAs(provider.GetRequiredService<PooledBindings>());
    }

    [Fact]
    public async Task A_pool_component_of_the_real_registration_runs_on_the_time_provider_of_the_container()
    {
        var clock = new FakeTimeProvider();
        using var provider = BuildLeaseProvider(services => services.AddSingleton<TimeProvider>(clock));
        var resource = new IdleResource();
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());

        provider.GetRequiredService<PooledHandles>().Open(binding, resource, closeWhenIdle: true);
        clock.Advance(PooledHandleLimits.IdleTimeout);

        await resource.Disposed.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task The_container_builds_the_registry_the_manager_the_pruner_the_verification_and_the_registrar()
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
        services.AddPermissivePluginGenerationGuard(WiredTypeId);
        services.AddClusterCapture(configuration);
        var store = Guid.NewGuid().ToString("N");
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(store).Options));
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        await using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>();
        var manager = provider.GetRequiredService<PluginInstanceManager>();
        provider.GetRequiredService<IWaitingInstanceStarts>().Should().BeSameAs(manager);
        _ = provider.GetRequiredService<IPluginVersionPruner>();
        var directoriesInUse = provider.GetRequiredService<PluginDirectoriesInUse>();
        provider.GetRequiredService<IPluginAssemblyHashes>().Should().BeSameAs(provider.GetRequiredService<PluginAssemblyHashes>());
        var verification = provider.GetRequiredService<IPooledTypeVerification>();
        var registrar = provider.GetRequiredService<PooledPartsRegistrar>();
        var records = provider.GetRequiredService<PluginRuntimeRecords>();
        verification.Should().BeOfType<PooledTypeVerification>();

        var declared = PooledFactories.MinimalDeclaration;
        var owner = new PooledPartsOwner(WiredTypeId, WiredAssemblyPath, "1.0.0", PluginManifestPermissions.Empty, declared);
        registrar.CommitMakingCurrent(owner, RegistryCommits.Immediate)(() => { });
        directoriesInUse.Snapshot().Should().Contain(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(WiredAssemblyPath))!));
        var describing = new DescribingPool(new PluginTypeDescriptor(WiredTypeId, declared.Factory! with { DisplayName = "Another plugin" }, declared.Parts));
        var source = new PooledTypeSource(WiredTypeId, "1.0.0", WiredAssemblyPath, "a1b2c3", declared);
        var replica = describing.Publish();
        using var publication = provider.GetRequiredService<PoolReplicaDirectory>().Publish(replica, _ => { }, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, source, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(60));
        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        await registrar.Withdrawn(WiredTypeId).WaitAsync(TimeSpan.FromSeconds(60));

        var outcome = records.Read(WiredTypeId).Blocks!;
        outcome.Result.Should().Be(PartSwapResult.NotSwapped);
        outcome.Reason.Should().Contain("does not match its manifest at factory.displayName").And.NotContain(PluginCallCodes.DeclarationMismatch);
    }

    private sealed class DescribingPool(PluginTypeDescriptor answer) : IPoolCaller
    {
        public PoolReplica Publish() => new(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, this, CancellationToken.None);

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult((TResponse)(object)answer);
    }

    private static ServiceProvider BuildClusterProvider()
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
        services.AddClusterCapture(configuration);
        var store = Guid.NewGuid().ToString("N");
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(store).Options));
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildLeaseProvider(Action<IServiceCollection>? configure = null, string? hostPath = null, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Plugins:Pools:Default:HostPath"] = hostPath,
            ["Plugins:PluginsDirectory"] = hostPath is null ? null : Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
        }.Concat(settings ?? new Dictionary<string, string?>()).ToDictionary()).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class IdleResource : IAsyncDisposable
    {
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => disposed.Task;

        public ValueTask DisposeAsync()
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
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

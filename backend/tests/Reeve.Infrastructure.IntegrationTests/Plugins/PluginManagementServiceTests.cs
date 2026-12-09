using System.Security.Cryptography;
using System.Text.Json;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Views;
using Reeve.Workloads.Testing;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginManagementServiceTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore assemblyChangeStore = Substitute.For<IPluginAssemblyChangeStore>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly Guid actorUserId = Guid.NewGuid();
    private readonly Reeve.Workloads.Abstractions.IActiveWorkloadIntentProvider activeIntents =
        Substitute.For<Reeve.Workloads.Abstractions.IActiveWorkloadIntentProvider>();

    public PluginManagementServiceTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pluginInstanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
        pluginInstanceManager.IsInstanceRunning(Arg.Any<Guid>()).Returns(true);
    }

    private (PluginManagementService Service, ReeveDbContext DbContext) CreateService(
        string testName,
        IReadOnlyDictionary<string, IPluginFactory>? factories = null,
        Reeve.Infrastructure.Plugins.Wasm.IWasmRegistryReconciler? wasmRegistryReconciler = null,
        IPluginInstalledArtifactDeleter? artifactDeleter = null,
        IReadOnlySet<string>? instancelessPluginTypeIds = null,
        IClusterMutexProvider? locks = null,
        bool freshDatabase = true,
        IEnumerable<Reeve.Application.Secrets.ISecretProvider>? secretProviders = null,
        IAuditWriter? audit = null,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? enforcer = null,
        Reeve.Cluster.IChangeLog? changeLog = null)
    {
        var dbContext = TestDbContextFactory.Create(testName, ensureFresh: freshDatabase);
        var registry = new PluginRegistry(
            factories ?? new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: instancelessPluginTypeIds);
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            dbContext,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var pluginsOptions = new TestOptionsMonitor<PluginsOptions>(new PluginsOptions());
        var service = new PluginManagementService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry(secretProviders ?? []),
            pluginInstanceManager,
            assemblyChangeStore,
            audit ?? auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.Context(dbContext),
            wasmRegistryReconciler: wasmRegistryReconciler,
            artifactDeleter: artifactDeleter,
            distributedLockProvider: locks ?? new InMemoryLocks(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: new ActivePluginUpdates(Reeve.Workloads.Testing.HostModuleStore.Context(dbContext), activeIntents),
            consentEnforcer: enforcer,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: changeLog ?? NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));
        return (service, dbContext);
    }

    private sealed class TestOptionsMonitor<T> : IOptionsMonitor<T>
        where T : class
    {
        public TestOptionsMonitor(T value) { CurrentValue = value; }
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static IPluginFactory CreateFactory(string typeId, string displayName = "Test Plugin", bool hasSensitiveFields = false)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        factory.DisplayName.Returns(displayName);
        factory.Description.Returns("A test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns(hasSensitiveFields
            ? [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
               new PluginConfigField("apiKey", "API Key", PluginConfigFieldType.Password, true, true, null, null)]
            : [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null)]);
        return factory;
    }

    [Fact]
    public async Task GetPluginTypesAsync_returns_registered_plugin_types()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, _) = CreateService(nameof(GetPluginTypesAsync_returns_registered_plugin_types), factories);

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(t => t.PluginTypeId == "plugin.test" && t.DisplayName == "Test Plugin");
    }

    [Fact]
    public async Task GetPluginTypesAsync_returns_instance_count_for_each_type()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(GetPluginTypesAsync_returns_instance_count_for_each_type), factories);

        dbContext.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "plugin.test", "Instance 1", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "plugin.test", "Instance 2", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(t => t.PluginTypeId == "plugin.test" && t.InstanceCount == 2);
    }

    [Fact]
    public async Task GetInstancesAsync_hides_the_platform_owned_system_instance()
    {
        var (service, _) = CreateService(nameof(GetInstancesAsync_hides_the_platform_owned_system_instance));

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        result.Should().NotContain(i => i.PluginTypeId == SeedIds.SystemPluginTypeId);
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteInstanceAsync_refuses_to_delete_the_platform_owned_system_instance()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_refuses_to_delete_the_platform_owned_system_instance));

        var action = async () => await service.DeleteInstanceAsync(actorUserId, SeedIds.SystemPluginInstanceId, CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == SeedIds.SystemPluginInstanceId))
            .Should().BeTrue("the platform-owned System instance is permanent and must never be removable");
    }

    [Fact]
    public async Task Deleting_an_instance_with_an_active_update_is_refused_and_deletes_nothing()
    {
        var (service, dbContext) = CreateService(nameof(Deleting_an_instance_with_an_active_update_is_refused_and_deletes_nothing));
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Updating", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var intentId = Guid.NewGuid();
        activeIntents.GetActiveIntentIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(intentId);

        var delete = () => service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var refusal = (await delete.Should().ThrowAsync<PluginUpdateInProgressException>()).Which;
        refusal.IntentId.Should().Be(intentId);
        refusal.Message.Should().Contain(instanceId.ToString()).And.Contain(intentId.ToString());
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeTrue();
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_an_instance_while_an_update_of_its_type_is_being_started_is_refused_and_deletes_nothing()
    {
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IClusterMutex?)null);
        var (service, dbContext) = CreateService(
            nameof(Deleting_an_instance_while_an_update_of_its_type_is_being_started_is_refused_and_deletes_nothing), locks: locks);
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "Plugin.Test ", "Starting", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var delete = () => service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var refusal = (await delete.Should().ThrowAsync<PluginUpdateInProgressException>()).Which;
        refusal.IntentId.Should().BeNull();
        refusal.Message.Should().Contain(instanceId.ToString()).And.Contain("being started");
        await locks.Received().TryAcquireAsync("plugin-update-start:plugin.test", Arg.Any<CancellationToken>());
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeTrue();
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_delete_refused_by_another_delete_of_its_type_says_so()
    {
        var (service, dbContext) = CreateService(
            nameof(A_delete_refused_by_another_delete_of_its_type_says_so), locks: new InMemoryLocks());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(first, "plugin.test", "First", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(second, "plugin.test", "Second", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        activeIntents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        var firstStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pluginInstanceManager.StopInstanceAsync(first, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            firstStopping.SetResult();
            await releaseFirst.Task;
        });

        var firstDelete = service.DeleteInstanceAsync(actorUserId, first, CancellationToken.None);
        await firstStopping.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var secondDelete = () => service.DeleteInstanceAsync(actorUserId, second, CancellationToken.None);

        var refusal = (await secondDelete.Should().ThrowAsync<PluginUpdateInProgressException>()).Which;
        refusal.IntentId.Should().BeNull();
        refusal.Message.Should().Contain(second.ToString()).And.Contain("another instance of its plugin type is being deleted");
        releaseFirst.SetResult();
        await firstDelete;
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == first)).Should().BeFalse();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == second)).Should().BeTrue();
        await service.DeleteInstanceAsync(actorUserId, second, CancellationToken.None);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == second)).Should().BeFalse(
            "the refusal is retryable once the first delete has released the key");
    }

    private sealed class InMemoryLocks : IClusterMutexProvider
    {
        private readonly HashSet<string> held = [];

        public IClusterMutex Hold(string lockKey)
        {
            lock (held)
            {
                if (!held.Add(lockKey))
                {
                    throw new InvalidOperationException("The test lock was already held.");
                }

                return new Handle(this, lockKey);
            }
        }

        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            lock (held)
            {
                return Task.FromResult<IClusterMutex?>(held.Add(lockKey) ? new Handle(this, lockKey) : null);
            }
        }

        private sealed class Handle(InMemoryLocks owner, string key) : IClusterMutex
        {
            public string Key => key;

            public string Token => "in-memory";

            public CancellationToken Lost => CancellationToken.None;

            public TimeSpan RemainingValidity { get; set; } = TimeSpan.FromSeconds(27);

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync()
            {
                lock (owner.held)
                {
                    owner.held.Remove(key);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Deleting_an_instance_holds_the_update_start_key_until_the_delete_has_committed()
    {
        var instanceId = Guid.NewGuid();
        bool? rowGoneAtRelease = null;
        ReeveDbContext? db = null;
        var held = Substitute.For<IClusterMutex>();
        held.DisposeAsync().Returns(_ =>
        {
            rowGoneAtRelease = !db!.PluginInstances.AsNoTracking().Any(pi => pi.Id == instanceId);
            return ValueTask.CompletedTask;
        });
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(held);
        var (service, dbContext) = CreateService(
            nameof(Deleting_an_instance_holds_the_update_start_key_until_the_delete_has_committed), locks: locks);
        db = dbContext;
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Deleting", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        activeIntents.GetActiveIntentIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns((Guid?)null);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        rowGoneAtRelease.Should().BeTrue("the key is released only after the delete committed");
    }

    [Fact]
    public async Task Deleting_an_instance_after_the_update_ended_deletes_it()
    {
        var (service, dbContext) = CreateService(nameof(Deleting_an_instance_after_the_update_ended_deletes_it));
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Updated", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        activeIntents.GetActiveIntentIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns((Guid?)null);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task Platform_owned_system_instance_is_not_addressable_by_any_instance_scoped_operation()
    {
        var (service, dbContext) = CreateService(nameof(Platform_owned_system_instance_is_not_addressable_by_any_instance_scoped_operation));
        var id = SeedIds.SystemPluginInstanceId;

        var operations = new (string Name, Func<Task> Invoke)[]
        {
            ("GetInstanceAsync", () => service.GetInstanceAsync(actorUserId, id, CancellationToken.None)),
            ("UpdateInstanceAsync", () => service.UpdateInstanceAsync(
                actorUserId, id, new UpdatePluginInstanceRequest("Renamed", null, new Dictionary<string, string>()), CancellationToken.None)),
            ("DeleteInstanceAsync", () => service.DeleteInstanceAsync(actorUserId, id, CancellationToken.None)),
            ("SetEnabledAsync", () => service.SetEnabledAsync(actorUserId, id, false, CancellationToken.None)),
            ("TriggerResyncAsync", () => service.TriggerResyncAsync(actorUserId, id, CancellationToken.None)),
            ("ReloadInstanceAsync", () => service.ReloadInstanceAsync(actorUserId, id, CancellationToken.None)),
            ("GetReloadPreviewAsync", () => service.GetReloadPreviewAsync(actorUserId, id, CancellationToken.None)),
        };

        foreach (var (name, invoke) in operations)
        {
            await invoke.Should().ThrowAsync<PluginInstanceNotFoundException>(
                "{0} must report the platform-owned System instance as absent", name);
        }

        var instance = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == id);
        instance.DisplayName.Should().Be("System");
        instance.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task GetInstancesAsync_returns_existing_instances()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(GetInstancesAsync_returns_existing_instances), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "My Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(i => i.Id == instanceId && i.DisplayName == "My Instance");
    }

    [Fact]
    public async Task GetInstanceAsync_throws_when_instance_not_found()
    {
        var (service, _) = CreateService(nameof(GetInstanceAsync_throws_when_instance_not_found));

        var action = async () => await service.GetInstanceAsync(actorUserId, Guid.NewGuid(), CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task GetInstanceAsync_returns_instance_when_found()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(GetInstanceAsync_returns_instance_when_found), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Found Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.Id.Should().Be(instanceId);
        result.DisplayName.Should().Be("Found Instance");
    }

    [Fact]
    public async Task CreateInstanceAsync_throws_when_plugin_type_not_found()
    {
        var (service, _) = CreateService(nameof(CreateInstanceAsync_throws_when_plugin_type_not_found));
        var request = new CreatePluginInstanceRequest("unknown.type", "My Instance", true, new Dictionary<string, string>());

        var action = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        await action.Should().ThrowAsync<PluginTypeNotFoundException>();
    }

    [Fact]
    public async Task CreateInstanceAsync_creates_instance_in_db()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(CreateInstanceAsync_creates_instance_in_db), factories);

        var request = new CreatePluginInstanceRequest("plugin.test", "New Instance", false, new Dictionary<string, string> { ["host"] = "localhost" });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        result.Should().NotBeNull();
        result.DisplayName.Should().Be("New Instance");
        dbContext.PluginInstances.Should().ContainSingle(i => i.DisplayName == "New Instance");
        dbContext.IntegrationStatuses.Should().ContainSingle(s => s.PluginInstanceId == result.Id);
    }

    [Fact]
    public async Task CreateInstanceAsync_refuses_while_the_type_cohort_is_open_and_allows_it_after_close()
    {
        var factory = CreateFactory("plugin.cohort");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.cohort"] = factory };
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_refuses_while_the_type_cohort_is_open_and_allows_it_after_close), factories);
        var existingInstanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(
            existingInstanceId, factory.PluginTypeId, "Existing", true, systemClock.UtcNow));
        var cohortId = Guid.NewGuid();
        var member = WorkloadUpdateIntent.Create(
            Guid.NewGuid(), existingInstanceId, "1.0.0", "2.0.0", systemClock.UtcNow,
            new WorkloadUpdateCohortPlace(cohortId, 0, 1));
        dbContext.Workloads().WorkloadUpdateIntents.Add(member);
        await dbContext.SaveAllAsync();
        var request = new CreatePluginInstanceRequest(
            factory.PluginTypeId, "New Instance", false, new Dictionary<string, string> { ["host"] = "localhost" });

        var refused = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        await refused.Should().ThrowAsync<PluginUpdateInProgressException>()
            .WithMessage("*update cohort in progress*");
        dbContext.PluginInstances.Should().ContainSingle(instance => instance.PluginTypeId == factory.PluginTypeId);

        member.Fail("cohort was abandoned", systemClock.UtcNow);
        member.MarkRollbackFailed("cohort rollback finished", systemClock.UtcNow);
        await dbContext.SaveAllAsync();

        var created = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        dbContext.PluginInstances.Should().Contain(instance => instance.Id == created.Id
            && instance.PluginTypeId == factory.PluginTypeId);
        dbContext.PluginInstances.Count(instance => instance.PluginTypeId == factory.PluginTypeId).Should().Be(2);
    }

    [Fact]
    public async Task CreateInstanceAsync_refuses_while_the_cohort_initiator_holds_the_normalized_type_lock()
    {
        var factory = CreateFactory("plugin.cohort");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.cohort"] = factory };
        var locks = new InMemoryLocks();
        await using var held = locks.Hold(PluginRepositoryService.UpdateStartLockKey("PLUGIN.COHORT"));
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_refuses_while_the_cohort_initiator_holds_the_normalized_type_lock), factories,
            locks: locks);
        var request = new CreatePluginInstanceRequest(
            factory.PluginTypeId, "New Instance", false, new Dictionary<string, string> { ["host"] = "localhost" });

        var refused = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        var exception = (await refused.Should().ThrowAsync<PluginUpdateInProgressException>()).Which;
        exception.Message.Should().Contain("being started");
        dbContext.PluginInstances.Should().NotContain(instance => instance.PluginTypeId == factory.PluginTypeId);
    }

    [Fact]
    public async Task CreateInstanceAsync_stores_the_factory_spelling_of_the_plugin_type_id()
    {
        var factory = CreateFactory("plugin.case");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.case"] = factory };
        var (service, dbContext) = CreateService(nameof(CreateInstanceAsync_stores_the_factory_spelling_of_the_plugin_type_id), factories);

        var request = new CreatePluginInstanceRequest("PLUGIN.Case", "Odd Spelling", false, new Dictionary<string, string> { ["host"] = "localhost" });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == result.Id).PluginTypeId.Should().Be("plugin.case",
            "the row must carry the one identity every case-folding reader resolves the factory under.");
    }

    private static IPluginFactory CreateIntegerFieldFactory(string typeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        factory.DisplayName.Returns("Integer Field Plugin");
        factory.Description.Returns("A test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("port", "Port", PluginConfigFieldType.Integer, true, false, null, null)
        ]);
        return factory;
    }

    [Fact]
    public async Task CreateInstanceAsync_rejects_non_integer_value_for_integer_field()
    {
        var factory = CreateIntegerFieldFactory("plugin.int");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.int"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_rejects_non_integer_value_for_integer_field), factories);

        var request = new CreatePluginInstanceRequest("plugin.int", "Bad Port", false, new Dictionary<string, string> { ["port"] = "not-a-number" });

        var action = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        await action.Should().ThrowAsync<PluginConfigFieldInvalidException>();
    }

    [Fact]
    public async Task CreateInstanceAsync_accepts_valid_integer_value_for_integer_field()
    {
        var factory = CreateIntegerFieldFactory("plugin.int");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.int"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_accepts_valid_integer_value_for_integer_field), factories);

        var request = new CreatePluginInstanceRequest("plugin.int", "Good Port", false, new Dictionary<string, string> { ["port"] = "8080" });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        result.Should().NotBeNull();
        result.DisplayName.Should().Be("Good Port");
    }

    private static IPluginFactory CreateTextFieldFactory(string typeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        factory.DisplayName.Returns("Text Field Plugin");
        factory.Description.Returns("A test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("cert", "Certificate", PluginConfigFieldType.LargeText, false, false, null, null)
        ]);
        return factory;
    }

    [Fact]
    public async Task CreateInstanceAsync_rejects_nul_in_text_field()
    {
        var factory = CreateTextFieldFactory("plugin.text");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.text"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_rejects_nul_in_text_field), factories);

        var request = new CreatePluginInstanceRequest("plugin.text", "Bad Host", false,
            new Dictionary<string, string> { ["host"] = "ab\0cd" });

        var action = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        var ex = (await action.Should().ThrowAsync<PluginConfigFieldInvalidException>()).Which;
        ex.InvalidFields.Should().Contain("host");
    }

    [Fact]
    public async Task CreateInstanceAsync_rejects_over_length_text_field()
    {
        var factory = CreateTextFieldFactory("plugin.text");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.text"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_rejects_over_length_text_field), factories);

        var request = new CreatePluginInstanceRequest("plugin.text", "Long Host", false,
            new Dictionary<string, string> { ["host"] = new string('a', 65537) });

        var action = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        await action.Should().ThrowAsync<PluginConfigFieldInvalidException>();
    }

    [Fact]
    public async Task CreateInstanceAsync_accepts_multiline_large_text_value()
    {
        var factory = CreateTextFieldFactory("plugin.text");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.text"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_accepts_multiline_large_text_value), factories);

        var pem = "-----BEGIN PRIVATE KEY-----\nMIIBVgIBADANBgkqhkiG9w0B\n-----END PRIVATE KEY-----\n";
        var request = new CreatePluginInstanceRequest("plugin.text", "PEM Instance", false,
            new Dictionary<string, string> { ["host"] = "localhost", ["cert"] = pem });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task CreateInstanceAsync_leaves_the_start_to_the_generation_walk()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_leaves_the_start_to_the_generation_walk), factories);

        var request = new CreatePluginInstanceRequest("plugin.test", "Enabled Instance", true, new Dictionary<string, string> { ["host"] = "localhost" });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(result.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(result.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(result.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateInstanceAsync_masks_sensitive_config_in_response()
    {
        var factory = CreateFactory("plugin.test", hasSensitiveFields: true);
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, _) = CreateService(nameof(CreateInstanceAsync_masks_sensitive_config_in_response), factories);

        var request = new CreatePluginInstanceRequest("plugin.test", "Secure Instance", false,
            new Dictionary<string, string> { ["host"] = "localhost", ["apiKey"] = "secret123" });

        var result = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        result.Config["apiKey"].Should().Be("***");
        result.Config["host"].Should().Be("localhost");
    }

    [Fact]
    public async Task UpdateInstanceAsync_binding_two_secret_references_writes_every_bind_audit_row_one_at_a_time()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("plugin.test");
        factory.DisplayName.Returns("Test Plugin");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password, false, true, null, null),
            new PluginConfigField("token", "Token", PluginConfigFieldType.Password, false, true, null, null)]);
        var provider = Substitute.For<Reeve.Application.Secrets.ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/adapter"]);
        var audit = new OneAtATimeAuditWriter();
        var (service, _) = CreateService(
            nameof(UpdateInstanceAsync_binding_two_secret_references_writes_every_bind_audit_row_one_at_a_time),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory },
            secretProviders: [provider], audit: audit);
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Camera", true,
                new Dictionary<string, string> { ["apiKey"] = "literal-key", ["token"] = "literal-token" }),
            CancellationToken.None);
        audit.Written.Clear();

        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string>
            {
                ["apiKey"] = "ref:home-vault:app/adapter#API_KEY",
                ["token"] = "ref:home-vault:app/adapter#TOKEN",
            }),
            CancellationToken.None);

        audit.Written.Where(entry => entry.Action == "secrets.bind").Should().HaveCount(2);
        audit.OverlapObserved.Should().BeFalse("the audit writer shares one scoped DbContext, which allows one operation at a time");
    }

    [Fact]
    public async Task UpdateInstanceAsync_enabling_releases_the_workloads_without_starting_the_instance()
    {
        var factory = CreateFactory("plugin.test");
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        var (service, dbContext) = CreateService(
            nameof(UpdateInstanceAsync_enabling_releases_the_workloads_without_starting_the_instance),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory },
            enforcer: enforcer);
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Adapter", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);

        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Adapter", true, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == created.Id).IsEnabled.Should().BeTrue();
        await enforcer.Received(1).EnforceInstanceAsync(created.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(created.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(created.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(created.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_disabling_holds_the_workloads_before_the_plugin_stops()
    {
        var factory = CreateFactory("plugin.test");
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow));
        var (service, _) = CreateService(
            nameof(UpdateInstanceAsync_disabling_holds_the_workloads_before_the_plugin_stops),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory },
            enforcer: enforcer);
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Adapter", true, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);

        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Adapter", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);

        Received.InOrder(() =>
        {
            enforcer.EnforceInstanceAsync(created.Id, Arg.Any<CancellationToken>());
            pluginInstanceManager.StopInstanceAsync(created.Id, Arg.Any<CancellationToken>());
        });
    }

    private sealed class OneAtATimeAuditWriter : IAuditWriter
    {
        private int active;

        public bool OverlapObserved { get; private set; }

        public List<ApplicationAuditEntry> Written { get; } = [];

        public async Task WriteAsync(ApplicationAuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref active) > 1) OverlapObserved = true;
            await Task.Delay(50, cancellationToken);
            lock (Written) Written.Add(entry);
            Interlocked.Decrement(ref active);
        }
    }

    [Fact(DisplayName = "a flat-form update echoing the masked sentinel preserves the stored secret")]
    public async Task UpdateInstanceAsync_maskedSentinel_preservesStoredSecret()
    {
        var factory = CreateFactory("plugin.test", hasSensitiveFields: true);
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_maskedSentinel_preservesStoredSecret), factories);

        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Secure", false,
                new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "super-secret" }),
            CancellationToken.None);

        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Secure", false,
                new Dictionary<string, string> { ["host"] = "h2", ["apiKey"] = "***" }),
            CancellationToken.None);

        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var stored = await store.GetInstanceConfigAsync(created.Id);
        stored["apiKey"].Should().Be("super-secret", because: "an unchanged masked secret must be retained, not overwritten with the literal mask");
        stored["host"].Should().Be("h2", because: "the non-sensitive field the operator changed must still be saved");
    }

    [Fact]
    public async Task A_password_field_the_schema_does_not_mark_sensitive_is_encrypted_masked_and_kept_by_a_masked_update()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("plugin.test");
        factory.DisplayName.Returns("Test Plugin");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("pin", "PIN", PluginConfigFieldType.Password, true, Sensitive: false, null, null)]);
        var (service, dbContext) = CreateService(
            nameof(A_password_field_the_schema_does_not_mark_sensitive_is_encrypted_masked_and_kept_by_a_masked_update),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory });

        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Pin", false,
                new Dictionary<string, string> { ["host"] = "h1", ["pin"] = "1234-pin" }),
            CancellationToken.None);
        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Pin", false, new Dictionary<string, string> { ["host"] = "h2", ["pin"] = "***" }),
            CancellationToken.None);

        created.Config["pin"].Should().Be("***");
        var key = created.Id.ToString("N");
        var row = await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(setting => setting.IntegrationKey == key && setting.SettingKey == "settings");
        row.ValueJson.Should().NotContain("1234-pin", "a Password field is secret-bearing whatever its Sensitive flag says");
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        (await store.GetInstanceConfigAsync(created.Id))["pin"].Should().Be("1234-pin");
    }

    [Fact]
    public async Task UpdateInstanceAsync_preserves_an_unreadable_secret_ciphertext_when_another_field_changes()
    {
        var factory = CreateFactory("plugin.test", hasSensitiveFields: true);
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_preserves_an_unreadable_secret_ciphertext_when_another_field_changes),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory });
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Secure", false,
                new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "original-secret" }),
            CancellationToken.None);

        var foreignStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance);
        await foreignStore.SaveInstanceConfigAsync(created.Id,
            new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "original-secret" },
            ["apiKey"], DateTimeOffset.UtcNow);
        dbContext.ChangeTracker.Clear();
        var before = (await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == created.Id.ToString("N") && row.SettingKey == "settings")).ValueJson;

        await service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Secure", false,
                new Dictionary<string, string> { ["host"] = "h2", ["apiKey"] = "***" }),
            CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        var after = (await dbContext.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == created.Id.ToString("N") && row.SettingKey == "settings")).ValueJson;
        using var beforeJson = JsonDocument.Parse(before);
        using var afterJson = JsonDocument.Parse(after);
        afterJson.RootElement.GetProperty("apiKey").GetString().Should().Be(
            beforeJson.RootElement.GetProperty("apiKey").GetString());
        afterJson.RootElement.GetProperty("host").GetString().Should().Be("h2");
    }

    [Fact]
    public async Task A_masked_round_trip_without_the_plugin_type_keeps_the_stored_ciphertext()
    {
        const string testName = nameof(A_masked_round_trip_without_the_plugin_type_keeps_the_stored_ciphertext);
        var (loaded, db) = CreateService(testName,
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test", hasSensitiveFields: true) });
        var created = await loaded.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Secure", false,
                new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "original-secret" }),
            CancellationToken.None);
        var rowKey = created.Id.ToString("N");
        var original = (await db.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == rowKey)).ValueJson;

        var (unloaded, db2) = CreateService(testName, freshDatabase: false);
        var read = await unloaded.GetInstanceAsync(actorUserId, created.Id, CancellationToken.None);
        read.Config["apiKey"].Should().Be("***");
        await unloaded.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Secure", false, new Dictionary<string, string>(read.Config) { ["host"] = "h2" }),
            CancellationToken.None);

        db2.ChangeTracker.Clear();
        var after = (await db2.IntegrationSettings.AsNoTracking().SingleAsync(row => row.IntegrationKey == rowKey)).ValueJson;
        using var beforeJson = JsonDocument.Parse(original);
        using var afterJson = JsonDocument.Parse(after);
        afterJson.RootElement.GetProperty("apiKey").GetString().Should().Be(beforeJson.RootElement.GetProperty("apiKey").GetString());
        afterJson.RootElement.GetProperty("host").GetString().Should().Be("h2");
    }

    [Fact]
    public async Task Archived_sensitive_names_do_not_remove_live_schema_masking_or_encryption()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("plugin.schema-secret");
        factory.DisplayName.Returns("Schema Secret Plugin");
        factory.Description.Returns("Test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, true, null, null)]);
        var (service, db) = CreateService(nameof(Archived_sensitive_names_do_not_remove_live_schema_masking_or_encryption),
            new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory });
        var instanceId = Guid.NewGuid();
        var instance = new PluginInstance(instanceId, factory.PluginTypeId, "Imported", false, systemClock.UtcNow);
        instance.SetSensitiveFieldNamesJson("[\"ApiToken\"]", systemClock.UtcNow);
        db.PluginInstances.Add(instance);
        await db.SaveAllAsync();
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(instanceId,
            new Dictionary<string, string> { ["Password"] = "imported-password", ["ApiToken"] = "archive-token" },
            ["ApiToken"], systemClock.UtcNow);

        var read = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        await service.UpdateInstanceAsync(actorUserId, instanceId,
            new UpdatePluginInstanceRequest("Imported", false,
                new Dictionary<string, string> { ["Password"] = "edited-password", ["ApiToken"] = "archive-token" }),
            CancellationToken.None);
        var persistedSetting = await db.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == instanceId.ToString("N") && row.SettingKey == "settings");

        read.Config["Password"].Should().Be("***");
        persistedSetting.ValueJson.Should().NotContain("edited-password");
    }

    [Fact]
    public async Task UpdateInstanceAsync_throws_when_instance_not_found()
    {
        var (service, _) = CreateService(nameof(UpdateInstanceAsync_throws_when_instance_not_found));
        var request = new UpdatePluginInstanceRequest("Updated Name", true, new Dictionary<string, string>());

        var action = async () => await service.UpdateInstanceAsync(actorUserId, Guid.NewGuid(), request, CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task UpdateInstanceAsync_updates_display_name()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_updates_display_name), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Old Name", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var request = new UpdatePluginInstanceRequest("New Name", true, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == instanceId).DisplayName.Should().Be("New Name");
    }

    [Fact]
    public async Task UpdateInstanceAsync_leaves_the_restart_to_the_generation_walk()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_leaves_the_restart_to_the_generation_walk), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", false, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetHealth(instanceId)
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));

        var request = new UpdatePluginInstanceRequest("Instance", true, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_with_null_IsEnabled_preserves_the_enabled_state()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_with_null_IsEnabled_preserves_the_enabled_state), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", isEnabled: true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var request = new UpdatePluginInstanceRequest("Renamed", IsEnabled: null, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == instanceId).IsEnabled
            .Should().BeTrue("a null IsEnabled must preserve the existing enabled state, not default it to false");
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_on_a_LIVE_enabled_instance_neither_stops_nor_restarts_inline()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_on_a_LIVE_enabled_instance_neither_stops_nor_restarts_inline), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        pluginInstanceManager.GetHealth(instanceId)
            .Returns(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow));

        var request = new UpdatePluginInstanceRequest("Instance", true, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_disabling_a_LIVE_instance_stops_it()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_disabling_a_LIVE_instance_stops_it), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        pluginInstanceManager.GetHealth(instanceId)
            .Returns(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow));

        var request = new UpdatePluginInstanceRequest("Instance", IsEnabled: false, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        await pluginInstanceManager.Received(1).StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_with_null_IsEnabled_keeps_disabled_instance_disabled()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_with_null_IsEnabled_keeps_disabled_instance_disabled), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", isEnabled: false, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var request = new UpdatePluginInstanceRequest("Renamed", IsEnabled: null, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == instanceId).IsEnabled
            .Should().BeFalse("a null IsEnabled must preserve the existing disabled state");
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_with_explicit_false_IsEnabled_disables_instance()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(UpdateInstanceAsync_with_explicit_false_IsEnabled_disables_instance), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", isEnabled: true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var request = new UpdatePluginInstanceRequest("Instance", IsEnabled: false, new Dictionary<string, string> { ["host"] = "localhost" });
        await service.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == instanceId).IsEnabled
            .Should().BeFalse("an explicit false must still disable the instance");
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Two_concurrent_edits_leave_the_revision_two_ahead()
    {
        var testName = nameof(Two_concurrent_edits_leave_the_revision_two_ahead);
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (first, firstDb) = CreateService(testName, factories);
        var (second, secondDb) = CreateService(testName, factories, freshDatabase: false);

        var instanceId = Guid.NewGuid();
        firstDb.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await firstDb.SaveAllAsync();

        var request = new UpdatePluginInstanceRequest("Instance", true, new Dictionary<string, string> { ["host"] = "localhost" });
        await first.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None);
        var before = await RevisionAsync(firstDb, instanceId);
        before.Should().Be(1, "each edit advances the row by one");

        await Task.WhenAll(
            first.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None),
            second.UpdateInstanceAsync(actorUserId, instanceId, request, CancellationToken.None));

        (await RevisionAsync(firstDb, instanceId)).Should().Be(before + 2,
            "both commits advanced the row, so neither edit's restart is lost");
        secondDb.Dispose();
    }

    private static Task<long> RevisionAsync(ReeveDbContext dbContext, Guid instanceId) =>
        dbContext.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => instance.ConfigRevision)
            .SingleAsync();

    [Fact]
    public async Task DeleteInstanceAsync_throws_when_instance_not_found()
    {
        var (service, _) = CreateService(nameof(DeleteInstanceAsync_throws_when_instance_not_found));

        var action = async () => await service.DeleteInstanceAsync(actorUserId, Guid.NewGuid(), CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task DeleteInstanceAsync_removes_instance_and_integration_status()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_removes_instance_and_integration_status));

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        dbContext.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), instanceId, IntegrationHealthStatus.Unknown, null, "Created."));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.PluginInstances.Should().NotContain(pi => pi.Id == instanceId);
        dbContext.IntegrationStatuses.Should().NotContain(s => s.PluginInstanceId == instanceId);
        Received.InOrder(() =>
        {
            pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
            pluginInstanceManager.ForgetInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task DeleteInstanceAsync_drops_the_plugin_grant_when_the_last_instance_of_the_type_is_removed()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_drops_the_plugin_grant_when_the_last_instance_of_the_type_is_removed));

        var instanceId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.grantowner", "Instance", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "plugin.grantowner",
            new[] { Reeve.PluginAbstractions.PluginPermissions.DevicesControl }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.PluginGrants.Any(g => g.PluginTypeId == "plugin.grantowner").Should().BeFalse();
    }

    [Fact]
    public async Task Removing_the_last_instance_of_a_type_that_is_not_installed_removes_its_assignment()
    {
        var (service, dbContext) = CreateService(nameof(Removing_the_last_instance_of_a_type_that_is_not_installed_removes_its_assignment));

        var instanceId = Guid.NewGuid();
        dbContext.PluginPools.Add(new PluginPool("edge", "Edge", "hash", systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.assigned", "Instance", true, systemClock.UtcNow));
        dbContext.PluginPoolAssignments.Add(new PluginPoolAssignment("plugin.assigned", "edge", systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginPoolAssignments.AsNoTracking().CountAsync(a => a.PluginTypeId == "plugin.assigned"))
            .Should().Be(0);
        (await dbContext.PluginPools.AsNoTracking().CountAsync(pool => pool.Id == "edge")).Should().Be(1);
    }

    [Fact]
    public async Task DeleteInstanceAsync_keeps_the_recorded_consent_while_another_instance_remains()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_keeps_the_recorded_consent_while_another_instance_remains));

        var repoId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(first, "plugin.stillthere", "A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(second, "plugin.stillthere", "B", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "plugin.stillthere",
            new[] { Reeve.PluginAbstractions.PluginPermissions.WorkloadsDeploy }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        dbContext.PluginGrants.Local.Single(g => g.RepositoryId == repoId).SetConsentedProfile(
            new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
                new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
                {
                    ["camera"] = new() { Kind = Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadKind.Service },
                }),
            systemClock.UtcNow);
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, first, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext).GetProfileAsync(repoId, "plugin.stillthere", CancellationToken.None))!
            .Workloads.Should().ContainKey("camera",
                "the consent itself survives, not merely a row that once held it.");
    }

    [Fact]
    public async Task DeleteInstanceAsync_keeps_the_grant_while_another_instance_of_the_type_remains()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_keeps_the_grant_while_another_instance_of_the_type_remains));

        var repoId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(first, "plugin.shared", "A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(second, "plugin.shared", "B", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "plugin.shared",
            new[] { Reeve.PluginAbstractions.PluginPermissions.DevicesRead }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, first, CancellationToken.None);

        dbContext.PluginGrants.Any(g => g.PluginTypeId == "plugin.shared").Should().BeTrue();
    }

    [Fact]
    public async Task DeleteInstanceAsync_keeps_the_grant_while_an_instance_differing_only_by_case_remains()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_keeps_the_grant_while_an_instance_differing_only_by_case_remains));

        var repoId = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var survivor = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(deleted, "acme-agent", "A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(survivor, "ACME-Agent", "B", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "acme-agent",
            new[] { Reeve.PluginAbstractions.PluginPermissions.DevicesRead }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, deleted, CancellationToken.None);

        dbContext.PluginGrants.Any(g => g.PluginTypeId == "acme-agent").Should().BeTrue(
            "a live instance of the same type still runs under the grant the case-folding readers would match.");
    }

    [Fact]
    public async Task DeleteInstanceAsync_keeps_the_consent_while_an_instance_differing_only_by_case_remains()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_keeps_the_consent_while_an_instance_differing_only_by_case_remains));

        var repoId = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var survivor = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(deleted, "acme-agent", "A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(survivor, "ACME-Agent", "B", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "acme-agent",
            new[] { Reeve.PluginAbstractions.PluginPermissions.WorkloadsDeploy }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        dbContext.PluginGrants.Local.Single(g => g.RepositoryId == repoId).SetConsentedProfile(
            new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
                new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
                {
                    ["camera"] = new() { Kind = Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadKind.Service },
                }),
            systemClock.UtcNow);
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, deleted, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext).GetProfileAsync(repoId, "acme-agent", CancellationToken.None)).Should().NotBeNull(
            "the module is still installed under the other spelling, so nothing revoked its approval.");
    }

    [Fact]
    public async Task Deleting_the_last_instance_of_an_installed_type_keeps_its_grant_and_consent()
    {
        var (service, dbContext) = CreateService(nameof(Deleting_the_last_instance_of_an_installed_type_keeps_its_grant_and_consent));

        var repoId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.installed", "Only", true, systemClock.UtcNow));
        dbContext.PluginInstallations.Add(new PluginInstallation(
            repoId, "plugin.installed", "3.9.0", Guid.NewGuid(), systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(repoId, "plugin.installed",
            new[] { Reeve.PluginAbstractions.PluginPermissions.WorkloadsDeploy }, Array.Empty<string>(), Array.Empty<string>(), systemClock.UtcNow));
        dbContext.PluginGrants.Local.Single(g => g.RepositoryId == repoId).SetConsentedProfile(
            new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
                new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
                {
                    ["adapter"] = new() { Kind = Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadKind.Service },
                }),
            systemClock.UtcNow);
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        dbContext.PluginGrants.Any(g => g.PluginTypeId == "plugin.installed").Should().BeTrue(
            "the type is still installed, and its uninstall is what retires the grant");
        (await Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext).GetProfileAsync(repoId, "plugin.installed", CancellationToken.None))
            .Should().NotBeNull("the next instance of the installed type deploys under this consent");
    }

    [Fact]
    public async Task CreateInstanceAsync_fills_a_required_field_left_out_with_the_default_its_factory_declares()
    {
        var factory = CreateFactory("plugin.defaulted");
        factory.ConfigurationSchema.Returns(
            [new PluginConfigField("AdapterInstanceId", "Adapter instance", PluginConfigFieldType.Text, true, false, "default", null)]);
        var (service, _) = CreateService(
            nameof(CreateInstanceAsync_fills_a_required_field_left_out_with_the_default_its_factory_declares),
            new Dictionary<string, IPluginFactory> { ["plugin.defaulted"] = factory });

        var created = await service.CreateInstanceAsync(actorUserId, new CreatePluginInstanceRequest(
            "plugin.defaulted", "Matter", false, new Dictionary<string, string>()), CancellationToken.None);

        created.Config.Should().Contain("AdapterInstanceId", "default");
    }

    [Fact]
    public async Task CreateInstanceAsync_refuses_a_required_field_sent_blank_even_when_it_declares_a_default()
    {
        var factory = CreateFactory("plugin.blanked");
        factory.ConfigurationSchema.Returns(
            [new PluginConfigField("AdapterInstanceId", "Adapter instance", PluginConfigFieldType.Text, true, false, "default", null)]);
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_refuses_a_required_field_sent_blank_even_when_it_declares_a_default),
            new Dictionary<string, IPluginFactory> { ["plugin.blanked"] = factory });

        var act = () => service.CreateInstanceAsync(actorUserId, new CreatePluginInstanceRequest(
            "plugin.blanked", "Matter", false, new Dictionary<string, string> { ["AdapterInstanceId"] = " " }),
            CancellationToken.None);

        (await act.Should().ThrowAsync<PluginRequiredFieldsMissingException>()).Which.MissingFields
            .Should().Equal("AdapterInstanceId");
        (await dbContext.PluginInstances.AnyAsync(pi => pi.PluginTypeId == "plugin.blanked")).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteInstanceAsync_removes_associated_logical_devices()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_removes_associated_logical_devices));

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));

        var source = new DeviceSource(instanceId, "src-1", "Light", "1.0.0", systemClock.UtcNow);
        var logicalDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Light", null, source, systemClock.UtcNow);
        dbContext.LogicalDevices.Add(logicalDevice);
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var deviceId = logicalDevice.Id;
        dbContext.LogicalDevices.Any(d => d.Id == deviceId).Should().BeFalse();
    }

    private sealed class RealDirectoryArtifactDeleter(string directoryPath) : IPluginInstalledArtifactDeleter
    {
        public int TryDeleteInstalledArtifact(string pluginTypeId)
        {
            if (!Directory.Exists(directoryPath))
                return 0;
            Directory.Delete(directoryPath, recursive: true);
            return 1;
        }

        public int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset firstStrikeUtc)
        {
            if (!Directory.Exists(directoryPath)
                || Directory.GetLastWriteTimeUtc(directoryPath) > firstStrikeUtc.UtcDateTime)
                return -1;
            Directory.Delete(directoryPath, recursive: true);
            return 1;
        }
    }

    [Fact]
    public async Task Deleting_the_last_instance_leaves_the_installation_and_the_artifact_alone()
    {
        var reconciler = Substitute.For<Reeve.Infrastructure.Plugins.Wasm.IWasmRegistryReconciler>();
        var artifactDirectory = Directory.CreateTempSubdirectory("plugin-artifact-alone-").FullName;
        try
        {
            var deleter = new RealDirectoryArtifactDeleter(artifactDirectory);
            var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
            var (service, dbContext) = CreateService(
                nameof(Deleting_the_last_instance_leaves_the_installation_and_the_artifact_alone),
                factories, reconciler, deleter,
                instancelessPluginTypeIds: new HashSet<string> { "plugin.test" });
            var instance = new PluginInstance(Guid.NewGuid(), "plugin.test", "Only", true, DateTimeOffset.UnixEpoch);
            dbContext.PluginInstances.Add(instance);
            dbContext.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), "plugin.test", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            await dbContext.SaveChangesAsync();

            await service.DeleteInstanceAsync(actorUserId, instance.Id, CancellationToken.None);

            (await dbContext.PluginInstallations.CountAsync()).Should().Be(1,
                "deleting the last instance is not an uninstall");
            Directory.Exists(artifactDirectory).Should().BeTrue(
                "the on-disk artifact must survive a last-instance delete until a real uninstall exists");
            reconciler.DidNotReceive().Evict(Arg.Any<string>());
        }
        finally
        {
            if (Directory.Exists(artifactDirectory))
                Directory.Delete(artifactDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task SetEnabledAsync_throws_when_instance_not_found()
    {
        var (service, _) = CreateService(nameof(SetEnabledAsync_throws_when_instance_not_found));

        var action = async () => await service.SetEnabledAsync(actorUserId, Guid.NewGuid(), true, CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task SetEnabledAsync_true_writes_the_row_and_leaves_the_start_to_the_generation_walk()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var enforcer = Substitute.For<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        var (service, dbContext) = CreateService(
            nameof(SetEnabledAsync_true_writes_the_row_and_leaves_the_start_to_the_generation_walk), factories, enforcer: enforcer);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", false, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.SetEnabledAsync(actorUserId, instanceId, true, CancellationToken.None);

        dbContext.PluginInstances.Single(i => i.Id == instanceId).IsEnabled.Should().BeTrue();
        await enforcer.Received(1).EnforceInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_true_on_an_enabled_row_records_a_plugin_instance_entry_and_restarts_nothing()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var changeLog = Substitute.For<Reeve.Cluster.IChangeLog>();
        var (service, dbContext) = CreateService(
            nameof(SetEnabledAsync_true_on_an_enabled_row_records_a_plugin_instance_entry_and_restarts_nothing), factories, changeLog: changeLog);
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.SetEnabledAsync(actorUserId, instanceId, true, CancellationToken.None);

        await changeLog.Received(1).AppendAsync(
            Arg.Any<System.Data.Common.DbTransaction>(),
            Arg.Is<IReadOnlyCollection<Reeve.Cluster.ChangeEntry>>(entries => entries.Any(entry =>
                entry.AggregateType == Reeve.Infrastructure.Plugins.Cluster.PluginInstanceConvergence.AggregateType
                && entry.AggregateKey == instanceId.ToString())),
            Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().RestartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_false_appends_exactly_one_plugin_instance_entry()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var changeLog = Substitute.For<Reeve.Cluster.IChangeLog>();
        var (service, dbContext) = CreateService(nameof(SetEnabledAsync_false_appends_exactly_one_plugin_instance_entry), factories, changeLog: changeLog);
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.SetEnabledAsync(actorUserId, instanceId, false, CancellationToken.None);

        await changeLog.Received(1).AppendAsync(
            Arg.Any<System.Data.Common.DbTransaction>(),
            Arg.Is<IReadOnlyCollection<Reeve.Cluster.ChangeEntry>>(entries =>
                entries.Count == 1 && entries.Single() == new Reeve.Cluster.ChangeEntry("plugin_instance", instanceId.ToString())),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_stops_plugin_when_enabled_false()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(SetEnabledAsync_stops_plugin_when_enabled_false), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.SetEnabledAsync(actorUserId, instanceId, false, CancellationToken.None);

        await pluginInstanceManager.Received(1).StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TriggerResyncAsync_throws_when_instance_not_found()
    {
        var (service, _) = CreateService(nameof(TriggerResyncAsync_throws_when_instance_not_found));

        var action = async () => await service.TriggerResyncAsync(actorUserId, Guid.NewGuid(), CancellationToken.None);

        await action.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task TriggerResyncAsync_throws_when_not_input_plugin()
    {
        var (service, dbContext) = CreateService(nameof(TriggerResyncAsync_throws_when_not_input_plugin));

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetInputPlugin(instanceId).Returns((IInputPlugin?)null);

        var action = async () => await service.TriggerResyncAsync(actorUserId, instanceId, CancellationToken.None);

        await action.Should().ThrowAsync<PluginNotInputException>();
    }

    [Fact]
    public async Task TriggerResyncAsync_calls_resync_on_input_plugin()
    {
        var (service, dbContext) = CreateService(nameof(TriggerResyncAsync_calls_resync_on_input_plugin));

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var inputPlugin = Substitute.For<IInputPlugin>();
        pluginInstanceManager.GetInputPlugin(instanceId).Returns(inputPlugin);

        var result = await service.TriggerResyncAsync(actorUserId, instanceId, CancellationToken.None);

        await inputPlugin.Received(1).TriggerResyncAsync(Arg.Any<CancellationToken>());
        result.Status.Should().Be("Accepted");
    }

    private static async Task<(string Path, string Sha)> WriteTempDllAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"asm-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(path, content);
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return (path, sha);
    }

    private List<ApplicationAuditEntry> ConfigureAuditCapture()
    {
        var captured = new List<ApplicationAuditEntry>();
        auditWriter
            .WriteAsync(Arg.Do<ApplicationAuditEntry>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return captured;
    }

    private static JsonElement SerializeMetadata(object? metadata)
        => JsonSerializer.SerializeToDocument(metadata).RootElement;

    [Fact]
    public async Task ReloadInstanceAsync_records_on_disk_toSha_when_change_store_is_empty_T_61()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(ReloadInstanceAsync_records_on_disk_toSha_when_change_store_is_empty_T_61),
            factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Reload Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var (assemblyPath, onDiskSha) = await WriteTempDllAsync(System.Text.Encoding.UTF8.GetBytes("fresh content"));
        try
        {
            const string loadedSha = "1111111111111111111111111111111111111111111111111111111111111111";
            pluginInstanceManager.GetHealthSnapshot(instanceId)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, assemblyPath, "plugin.test"));
            pluginInstanceManager.GetLoadedAssemblySha(assemblyPath).Returns(loadedSha);

            assemblyChangeStore.GetPendingSha(assemblyPath).Returns((string?)null);

            var captured = ConfigureAuditCapture();

            var response = await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);

            response.Should().NotBeNull();

            var requested = captured.Should().ContainSingle(e => e.Action == "plugin.reload.requested").Subject;
            var metadata = SerializeMetadata(requested.Metadata);
            metadata.GetProperty("fromSha").GetString().Should().Be(loadedSha,
                "fromSha is the in-memory loaded SHA (unchanged)");
            metadata.GetProperty("toSha").GetString().Should().Be(onDiskSha,
                "toSha MUST be read from disk, not from the empty change-store");
        }
        finally
        {
            File.Delete(assemblyPath);
        }
    }

    [Fact]
    public async Task ReloadInstanceAsync_records_on_disk_toSha_even_when_change_store_has_entry_T_61()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(ReloadInstanceAsync_records_on_disk_toSha_even_when_change_store_has_entry_T_61),
            factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Reload Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var (assemblyPath, onDiskSha) = await WriteTempDllAsync(System.Text.Encoding.UTF8.GetBytes("sanity content"));
        try
        {
            const string loadedSha = "2222222222222222222222222222222222222222222222222222222222222222";
            const string stalePendingSha = "3333333333333333333333333333333333333333333333333333333333333333";
            pluginInstanceManager.GetHealthSnapshot(instanceId)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, assemblyPath, "plugin.test"));
            pluginInstanceManager.GetLoadedAssemblySha(assemblyPath).Returns(loadedSha);
            assemblyChangeStore.GetPendingSha(assemblyPath).Returns(stalePendingSha);

            var captured = ConfigureAuditCapture();

            await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);

            var requested = captured.Should().ContainSingle(e => e.Action == "plugin.reload.requested").Subject;
            var metadata = SerializeMetadata(requested.Metadata);
            metadata.GetProperty("toSha").GetString().Should().Be(onDiskSha,
                "change-store is no longer consulted; toSha is always the on-disk hash");
            metadata.GetProperty("toSha").GetString().Should().NotBe(stalePendingSha,
                "the stale change-store value must not appear in the audit row");
        }
        finally
        {
            File.Delete(assemblyPath);
        }
    }

    [Fact]
    public async Task ReloadInstanceAsync_records_null_toSha_when_assembly_file_missing_T_61()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(ReloadInstanceAsync_records_null_toSha_when_assembly_file_missing_T_61),
            factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Reload Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll");
        const string loadedSha = "4444444444444444444444444444444444444444444444444444444444444444";
        pluginInstanceManager.GetHealthSnapshot(instanceId)
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, missingPath, "plugin.test"));
        pluginInstanceManager.GetLoadedAssemblySha(missingPath).Returns(loadedSha);
        assemblyChangeStore.GetPendingSha(missingPath).Returns((string?)null);

        var captured = ConfigureAuditCapture();

        var response = await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        response.Should().NotBeNull("reload must not throw when the DLL is missing on disk");

        var requested = captured.Should().ContainSingle(e => e.Action == "plugin.reload.requested").Subject;
        var metadata = SerializeMetadata(requested.Metadata);
        metadata.GetProperty("toSha").ValueKind.Should().Be(JsonValueKind.Null,
            "toSha is null when the on-disk file cannot be hashed (graceful degradation)");
        metadata.GetProperty("fromSha").GetString().Should().Be(loadedSha,
            "fromSha (the loaded value) is unaffected by an on-disk read failure");
    }

    [Fact(DisplayName = "a failed create (class-22 config fault) rolls back, leaving no orphan instance")]
    public async Task CreateInstanceAsync_configFault_rollsBack_leavingNoOrphan()
    {
        var factory = CreateFactory("plugin.test", hasSensitiveFields: true);
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(CreateInstanceAsync_configFault_rollsBack_leavingNoOrphan), factories);

        var request = new CreatePluginInstanceRequest("plugin.test", "Orphan Test", false,
            new Dictionary<string, string> { ["host"] = "bad" + (char)0 + "host", ["apiKey"] = "secret" });

        var act = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.PluginTypeId == "plugin.test"))
            .Should().BeFalse(because: "a failed create must roll back atomically — no orphan instance row may remain");
    }

    [Fact(DisplayName = "deleting an instance removes its cloud exposures (no FK block, instance deletable)")]
    public async Task DeleteInstanceAsync_removesItsCloudExposures_noFkBlock()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_removesItsCloudExposures_noFkBlock), factories);

        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Exposure Owner", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "0xCAFE0001", "Other Device", "Light", null, DeviceAvailability.Online, systemClock.UtcNow);
        await dbContext.SaveAllAsync();
        dbContext.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, created.Id, null, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, created.Id, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.Id == created.Id))
            .Should().BeFalse(because: "the instance must delete despite an exposure it created on another plugin's device");
        (await dbContext.DeviceCloudExposures.AsNoTracking().AnyAsync(e => e.PluginInstanceId == created.Id))
            .Should().BeFalse(because: "the instance's exposures must be removed with it");
    }

    [Fact]
    public async Task Uninstalling_the_last_writer_keeps_the_bridge_keys_of_a_device_another_plugin_sources()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(nameof(Uninstalling_the_last_writer_keeps_the_bridge_keys_of_a_device_another_plugin_sources), factories);
        var writer = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Writer", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);
        var sourceInstanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "0xCAFE0002", "Lamp", "Light", null, DeviceAvailability.Online, systemClock.UtcNow, sourceInstanceId);
        await dbContext.SaveAllAsync();
        dbContext.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, writer.Id,
            JsonDocument.Parse("""{"zone":"hall","isExposed":true,"matterBridgeName":"Korytarz"}"""), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, writer.Id, CancellationToken.None);

        var row = await dbContext.DeviceCloudExposures.AsNoTracking().SingleAsync(e => e.LogicalDeviceId == deviceId);
        row.PluginInstanceId.Should().Be(sourceInstanceId, "the row moves to a plugin that still sources the device");
        var blob = row.MetadataJson!.RootElement;
        blob.GetProperty("isExposed").GetBoolean().Should().BeTrue();
        blob.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        blob.TryGetProperty("zone", out _).Should().BeFalse("the departing plugin's own keys go with it");
    }

    [Fact]
    public async Task Uninstalling_a_writer_whose_row_holds_only_its_own_keys_removes_the_row()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(nameof(Uninstalling_a_writer_whose_row_holds_only_its_own_keys_removes_the_row), factories);
        var writer = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Writer", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "0xCAFE0003", "Lamp", "Light", null, DeviceAvailability.Online, systemClock.UtcNow);
        await dbContext.SaveAllAsync();
        dbContext.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, writer.Id, JsonDocument.Parse("""{"zone":"hall"}"""), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, writer.Id, CancellationToken.None);

        (await dbContext.DeviceCloudExposures.AsNoTracking().AnyAsync(e => e.LogicalDeviceId == deviceId)).Should().BeFalse();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.Id == writer.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Uninstalling_the_only_source_of_a_device_deletes_the_device_and_its_bridge_keys_with_it()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(nameof(Uninstalling_the_only_source_of_a_device_deletes_the_device_and_its_bridge_keys_with_it), factories);
        var owner = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Owner", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "0xCAFE0004", "Lamp", "Light", null, DeviceAvailability.Online, systemClock.UtcNow, owner.Id);
        await dbContext.SaveAllAsync();
        dbContext.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, owner.Id,
            JsonDocument.Parse("""{"isExposed":true,"matterBridgeName":"Korytarz"}"""), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, owner.Id, CancellationToken.None);

        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == deviceId)).Should().BeFalse();
        (await dbContext.DeviceCloudExposures.AsNoTracking().AnyAsync(e => e.LogicalDeviceId == deviceId)).Should().BeFalse();
    }

    [Fact]
    public async Task GetInstancesAsync_stamps_RequiresRestart_from_manager_state()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_stamps_RequiresRestart_from_manager_state), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Pending Restart", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetRequiresRestart(instanceId)
            .Returns("WASM register declined: unsupported ABI 0.5.0");

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.RequiresRestart.Should().BeTrue(
            "a non-null manager reason means the instance is not hot-usable");
        mapped.RestartReason.Should().Be("WASM register declined: unsupported ABI 0.5.0");
    }

    [Fact]
    public async Task GetInstancesAsync_leaves_RequiresRestart_false_when_manager_has_no_reason()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_leaves_RequiresRestart_false_when_manager_has_no_reason), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Healthy Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetRequiresRestart(instanceId).Returns((string?)null);

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.RequiresRestart.Should().BeFalse();
        mapped.RestartReason.Should().BeNull();
    }

    [Fact]
    public async Task GetInstancesAsync_surfaces_the_rejection_reason_and_no_restart()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_surfaces_the_rejection_reason_and_no_restart), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Rejected Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetRequiresRestart(instanceId).Returns((string?)null);
        pluginInstanceManager.GetHostUpgradeRequired(instanceId).Returns((string?)null);
        pluginInstanceManager.GetArtifactRejected(instanceId).Returns("echo_mismatch");

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.ArtifactRejectedReason.Should().Be("echo_mismatch",
            "the refusal names the check the operator must act on, so it must reach the instance badge");
        mapped.RequiresRestart.Should().BeFalse("the next boot refuses this registration again, so a restart is not offered");
        mapped.HostUpgradeReason.Should().BeNull();
    }

    [Fact]
    public async Task ListInstances_reports_the_version_from_the_installation_record()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(
            nameof(ListInstances_reports_the_version_from_the_installation_record), factories);
        dbContext.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "plugin.test", "Test", true, DateTimeOffset.UnixEpoch));
        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "plugin.test", "5.6.7", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await dbContext.SaveChangesAsync();

        var instances = await service.GetInstancesAsync(Guid.NewGuid(), CancellationToken.None);

        instances.Single().InstalledVersion.Should().Be("5.6.7");
    }

    [Fact]
    public async Task GetInstancesAsync_ReturnsInstalledVersion_FromInstallationRecord_NotStaleGrant()
    {
        var factory = CreateFactory("acme.foo");
        var factories = new Dictionary<string, IPluginFactory> { ["acme.foo"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_ReturnsInstalledVersion_FromInstallationRecord_NotStaleGrant), factories);

        var repoId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "acme.foo", "Foo", true, systemClock.UtcNow));
        dbContext.PluginGrants.Add(new PluginGrant(
            repoId, "acme.foo", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            systemClock.UtcNow, installedVersion: "9.9.9-stale-grant"));
        dbContext.PluginInstallations.Add(new PluginInstallation(
            repoId, "acme.foo", "1.0.0", Guid.NewGuid(), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.InstalledVersion.Should().Be("1.0.0",
            because: "the durable installation record must win even when a stale grant disagrees");
    }

    [Fact]
    public async Task GetInstancesAsync_ReturnsInstalledVersion_FromLatestUpdatedInstallation_WhenMultipleRepositoriesInstalledSameType()
    {
        var factory = CreateFactory("acme.multi");
        var factories = new Dictionary<string, IPluginFactory> { ["acme.multi"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_ReturnsInstalledVersion_FromLatestUpdatedInstallation_WhenMultipleRepositoriesInstalledSameType), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "acme.multi", "Multi", true, systemClock.UtcNow));

        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme.multi", "1.0.0", Guid.NewGuid(), systemClock.UtcNow.AddMinutes(10)));
        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme.multi", "9.0.0", Guid.NewGuid(), systemClock.UtcNow.AddMinutes(1)));

        await dbContext.SaveAllAsync();

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.InstalledVersion.Should().Be("1.0.0",
            because: "the installation with the LATER UpdatedAtUtc must win the tie-break, even though it was " +
                     "inserted first and sorts lower alphabetically than the other installation's version");
    }

    [Fact]
    public async Task GetInstancesAsync_ReturnsNullInstalledVersion_WhenNoInstallationRecord()
    {
        var factory = CreateFactory("acme.bar");
        var factories = new Dictionary<string, IPluginFactory> { ["acme.bar"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_ReturnsNullInstalledVersion_WhenNoInstallationRecord), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "acme.bar", "Bar", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.InstalledVersion.Should().BeNull();
    }

    [Fact]
    public async Task GetInstancesAsync_ReturnsInstalledVersion_WhenInstallationRecordCaseDiffersFromInstance()
    {
        var factory = CreateFactory("Acme.CaseTest");
        var factories = new Dictionary<string, IPluginFactory> { ["Acme.CaseTest"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_ReturnsInstalledVersion_WhenInstallationRecordCaseDiffersFromInstance), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "Acme.CaseTest", "Case Test", true, systemClock.UtcNow));
        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme.casetest", "3.4.5", Guid.NewGuid(), systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.InstalledVersion.Should().Be("3.4.5",
            because: "the installation record's PluginTypeId case must not have to match the instance's exactly");
    }

    private const string ConsentTypeId = "plugin.consent.grant.test";

    private static IPluginFactory CreateHttpOutboundFactory(string typeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        factory.DisplayName.Returns("Http Outbound Plugin");
        factory.Description.Returns("A plugin that requests http.outbound.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns(Array.Empty<PluginConfigField>());
        factory.RequestedPermissions.Returns(new[] { "http.outbound" });
        factory.RequestedDeviceTypes.Returns(Array.Empty<string>());
        factory.RequestedHosts.Returns(new[] { "*" });
        return factory;
    }

    [Fact]
    public async Task CreateInstanceAsync_writes_an_explicit_grant_from_the_consent_selection()
    {
        var factory = CreateHttpOutboundFactory(ConsentTypeId);
        var factories = new Dictionary<string, IPluginFactory> { [ConsentTypeId] = factory };
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_writes_an_explicit_grant_from_the_consent_selection), factories);

        var request = new CreatePluginInstanceRequest(
            ConsentTypeId, "My instance", IsEnabled: false,
            Config: new Dictionary<string, string>(),
            Grant: new PluginGrantSelection(["http.outbound"], [], ["*"]));
        var created = await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        var grant = await dbContext.PluginGrants.SingleAsync(g => g.PluginTypeId == ConsentTypeId);
        grant.GrantedCodes().Should().Equal("http.outbound");
        grant.GrantedHosts().Should().Equal("*");
        created.Id.Should().NotBeEmpty();
    }

    [Fact]
    public async Task CreateInstanceAsync_rejects_an_over_grant_with_400()
    {
        var factory = CreateHttpOutboundFactory(ConsentTypeId + ".reject");
        var factories = new Dictionary<string, IPluginFactory> { [ConsentTypeId + ".reject"] = factory };
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_rejects_an_over_grant_with_400), factories);

        var request = new CreatePluginInstanceRequest(
            ConsentTypeId + ".reject", "My instance", IsEnabled: false,
            Config: new Dictionary<string, string>(),
            Grant: new PluginGrantSelection(["devices.control"], [], []));
        var act = () => service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();
        (await dbContext.PluginGrants.AnyAsync(g => g.PluginTypeId == ConsentTypeId + ".reject")).Should().BeFalse();
    }

    [Fact]
    public async Task CreateInstanceAsync_does_not_clobber_an_existing_type_grant()
    {
        var factory = CreateHttpOutboundFactory(ConsentTypeId + ".noclobber");
        var factories = new Dictionary<string, IPluginFactory> { [ConsentTypeId + ".noclobber"] = factory };
        var (service, dbContext) = CreateService(
            nameof(CreateInstanceAsync_does_not_clobber_an_existing_type_grant), factories);

        await service.CreateInstanceAsync(actorUserId, new CreatePluginInstanceRequest(
            ConsentTypeId + ".noclobber", "first", false, new Dictionary<string, string>(),
            Grant: new PluginGrantSelection([], [], [])), CancellationToken.None);
        await service.CreateInstanceAsync(actorUserId, new CreatePluginInstanceRequest(
            ConsentTypeId + ".noclobber", "second", false, new Dictionary<string, string>(),
            Grant: new PluginGrantSelection(["http.outbound"], [], ["*"])), CancellationToken.None);
        var grant = await dbContext.PluginGrants.SingleAsync(g => g.PluginTypeId == ConsentTypeId + ".noclobber");
        grant.GrantedCodes().Should().BeEmpty();
    }

    [Fact]
    public async Task GetPluginTypesAsync_projects_the_factory_requested_permission_set()
    {
        const string testTypeId = "plugin.consent.test";

        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(testTypeId);
        factory.DisplayName.Returns("Consent Test Plugin");
        factory.Description.Returns("A consent test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([]);
        factory.RequestedPermissions.Returns(["http.outbound"]);
        factory.RequestedDeviceTypes.Returns([]);
        factory.RequestedHosts.Returns(["*"]);

        var factories = new Dictionary<string, IPluginFactory> { [testTypeId] = factory };
        var (service, _) = CreateService(
            nameof(GetPluginTypesAsync_projects_the_factory_requested_permission_set), factories);

        var types = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        var type = types.Single(t => t.PluginTypeId == testTypeId);
        type.RequestedPermissions.Should().ContainSingle(p => p.Code == "http.outbound");
        type.RequestedHosts.Should().Contain("*");
    }

    private sealed class ActionFlowLivePlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow(), new GatedFlow()];
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class GatedFlow : IInstanceActionFlow
        {
            public string ActionId => "phone";
            public string Label => "Use this phone";
            public string? RequiredClientCapability => "test.capability";
            public ConfigFlowStep StartStep => ConfigFlowStep.ClientValue("s1", "Value", "test.kind");
            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new()));
        }

        private sealed class Flow : IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission a device";
            public ConfigFlowStep StartStep => ConfigFlowStep.Form("s1", "Enter code", []);
            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new()));
        }
    }

    [Fact]
    public async Task GetInstanceAsync_surfaces_flow_action_for_action_flow_provider()
    {
        var factory = CreateFactory("plugin.action");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.action"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstanceAsync_surfaces_flow_action_for_action_flow_provider), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.action", "Action Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new ActionFlowLivePlugin());

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.InstanceActions.Should().NotBeNull();
        var flowAction = result.InstanceActions!.Single(a => a.ActionId == "commission");
        flowAction.Kind.Should().Be(PluginInstanceActionKind.Flow);
        flowAction.Label.Should().Be("Commission a device");
        flowAction.SupportedDeviceTypes.Should().BeEmpty();
        flowAction.RequiredClientCapability.Should().BeNull();
        result.InstanceActions!.Single(a => a.ActionId == "phone").RequiredClientCapability.Should().Be("test.capability");
    }

    private sealed class ViewLivePlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> Views =>
        [
            new PluginViewDescriptor("status", "Status"),
            new PluginViewDescriptor("network", "Network"),
        ];
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(new PluginViewContent("Markdown", "x"));
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetInstanceAsync_surfaces_views_for_view_provider()
    {
        var factory = CreateFactory("plugin.view");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.view"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstanceAsync_surfaces_views_for_view_provider), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.view", "View Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new ViewLivePlugin());

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.Views.Should().NotBeNull();
        result.Views!.Should().HaveCount(2);
        result.Views.Should().ContainSingle(v => v.ViewId == "status" && v.Label == "Status");
        result.Views.Should().ContainSingle(v => v.ViewId == "network" && v.Label == "Network");
    }

    [Fact]
    public async Task GetInstanceAsync_omits_views_when_plugin_is_not_a_view_provider()
    {
        var factory = CreateFactory("plugin.noview");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.noview"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstanceAsync_omits_views_when_plugin_is_not_a_view_provider), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.noview", "No View Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.Views.Should().BeNull("a live plugin that does not expose views must omit the Views property");
    }

    [Fact]
    public async Task GetInstanceAsync_omits_views_when_instance_is_stopped()
    {
        var factory = CreateFactory("plugin.stopped");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.stopped"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstanceAsync_omits_views_when_instance_is_stopped), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.stopped", "Stopped Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.Views.Should().BeNull("a stopped instance has no runtime object to introspect, so Views must be omitted");
    }

    private sealed class NavLivePlugin : IReevePlugin, IPluginNavigationProvider, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        [
            new PluginNavEntryDescriptor("Matter", "status", "hub"),
            new PluginNavEntryDescriptor("Thread", "network"),
        ];
        public IReadOnlyCollection<PluginViewDescriptor> Views =>
        [
            new PluginViewDescriptor("status", "Status"),
            new PluginViewDescriptor("network", "Network"),
        ];
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(new PluginViewContent("Markdown", "x"));
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_enforces_integrations_manage_permission()
    {
        var (service, _) = CreateService(nameof(GetNavigationEntriesAsync_enforces_integrations_manage_permission));
        authorizationService
            .EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("denied"));

        var act = async () => await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_emits_one_entry_per_descriptor_for_enabled_live_provider()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_emits_one_entry_per_descriptor_for_enabled_live_provider), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Nav Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new NavLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().ContainSingle(e =>
            e.InstanceId == instanceId && e.PluginTypeId == "plugin.nav"
            && e.Label == "Matter" && e.ViewId == "status" && e.Icon == "hub");
        result.Should().ContainSingle(e =>
            e.InstanceId == instanceId && e.PluginTypeId == "plugin.nav"
            && e.Label == "Thread" && e.ViewId == "network" && e.Icon == null);
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_skips_disabled_instances()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_skips_disabled_instances), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Disabled Nav", false, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new NavLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty("a disabled instance must not contribute sidebar navigation");
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_skips_stopped_instances()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_skips_stopped_instances), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Stopped Nav", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty("a stopped (not live) instance contributes no navigation");
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_skips_live_instances_that_are_not_navigation_providers()
    {
        var factory = CreateFactory("plugin.nonnav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nonnav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_skips_live_instances_that_are_not_navigation_providers), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nonnav", "Non-nav", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty("a live plugin that is not a navigation provider contributes nothing");
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_aggregates_across_multiple_enabled_live_instances()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_aggregates_across_multiple_enabled_live_instances), factories);

        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceA, "plugin.nav", "Nav A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(instanceB, "plugin.nav", "Nav B", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceA).Returns(new NavLivePlugin());
        pluginInstanceManager.GetLoadedPlugin(instanceB).Returns(new NavLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().HaveCount(4);
        result.Where(e => e.InstanceId == instanceA).Should().HaveCount(2);
        result.Where(e => e.InstanceId == instanceB).Should().HaveCount(2);
    }

    private sealed class ThrowingViewLivePlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> Views => throw new InvalidOperationException("boom-views");
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(null);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingActionFlowLivePlugin : IReevePlugin, IInstanceActionFlowProvider, INotificationSink
    {
        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => throw new InvalidOperationException("boom-flows");
        public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<NotificationChannelResult>>([]);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingNavLivePlugin : IReevePlugin, IPluginNavigationProvider, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries => throw new InvalidOperationException("boom-nav");
        public IReadOnlyCollection<PluginViewDescriptor> Views => [new PluginViewDescriptor("status", "Status")];
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(null);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetInstancesAsync_degrades_when_a_views_getter_throws_and_still_lists_other_instances()
    {
        var factory = CreateFactory("plugin.view");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.view"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_degrades_when_a_views_getter_throws_and_still_lists_other_instances), factories);

        var badId = Guid.NewGuid();
        var goodId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(badId, "plugin.view", "Bad Views", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(goodId, "plugin.view", "Good Views", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(badId).Returns(new ThrowingViewLivePlugin());
        pluginInstanceManager.GetLoadedPlugin(goodId).Returns(new ViewLivePlugin());

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var bad = result.Single(r => r.Id == badId);
        bad.Views.Should().BeNull("a throwing Views getter must degrade to omitted views, not break the list");
        var good = result.Single(r => r.Id == goodId);
        good.Views.Should().NotBeNull();
        good.Views!.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetInstanceAsync_degrades_when_action_flows_getter_throws_but_keeps_other_actions()
    {
        var factory = CreateFactory("plugin.action");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.action"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstanceAsync_degrades_when_action_flows_getter_throws_but_keeps_other_actions), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.action", "Bad Flows", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new ThrowingActionFlowLivePlugin());

        var result = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        result.Should().NotBeNull();
        result.InstanceActions.Should().NotBeNull();
        result.InstanceActions!.Should().Contain(a => a.Kind == PluginInstanceActionKind.TestNotification);
        result.InstanceActions!.Should().NotContain(a => a.Kind == PluginInstanceActionKind.Flow,
            "a throwing InstanceActionFlows getter must omit the flow actions, not break the response");
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_skips_provider_whose_entries_getter_throws_but_keeps_siblings()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_skips_provider_whose_entries_getter_throws_but_keeps_siblings), factories);

        var badId = Guid.NewGuid();
        var goodId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(badId, "plugin.nav", "Bad Nav", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(goodId, "plugin.nav", "Good Nav", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(badId).Returns(new ThrowingNavLivePlugin());
        pluginInstanceManager.GetLoadedPlugin(goodId).Returns(new NavLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().NotBeEmpty().And.OnlyContain(e => e.InstanceId == goodId);
        result.Should().HaveCount(2);
    }

    private sealed class DanglingNavLivePlugin : IReevePlugin, IPluginNavigationProvider, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        [
            new PluginNavEntryDescriptor("Real", "status"),
            new PluginNavEntryDescriptor("Dangling", "does-not-exist"),
        ];
        public IReadOnlyCollection<PluginViewDescriptor> Views =>
        [
            new PluginViewDescriptor("status", "Status"),
        ];
        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => Task.FromResult<PluginViewContent?>(new PluginViewContent("Markdown", "x"));
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NavOnlyLivePlugin : IReevePlugin, IPluginNavigationProvider
    {
        public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        [
            new PluginNavEntryDescriptor("Orphan", "status"),
        ];
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_drops_entries_targeting_an_undeclared_view()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_drops_entries_targeting_an_undeclared_view), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Dangling Nav", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new DanglingNavLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle();
        result.Single().ViewId.Should().Be("status");
        result.Should().NotContain(e => e.ViewId == "does-not-exist");
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_drops_all_entries_when_plugin_is_not_a_view_provider()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetNavigationEntriesAsync_drops_all_entries_when_plugin_is_not_a_view_provider), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Nav Only", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetLoadedPlugin(instanceId).Returns(new NavOnlyLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty("a nav provider that exposes no views can have no renderable view target");
    }

    [Fact]
    public async Task UninstallType_refuses_when_the_stored_id_differs_by_case_and_the_request_is_padded()
    {
        var (service, dbContext) = CreateService(
            nameof(UninstallType_refuses_when_the_stored_id_differs_by_case_and_the_request_is_padded));

        dbContext.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "ACME-Agent", "Kitchen agent", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var act = () => service.UninstallTypeAsync(actorUserId, "  acme-agent  ", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginTypeHasInstancesException>(
            "the row still belongs to the type being uninstalled once Postgres, not LINQ, evaluates the match");
        thrown.Which.InstanceNames.Should().ContainSingle().Which.Should().Be("Kitchen agent");
        thrown.Which.PluginTypeId.Should().Be("acme-agent",
            "padding is transport noise, and a refusal that renders it reads as a different plugin id");
    }

    [Fact]
    public async Task UninstallType_refuses_a_request_cased_differently_and_quotes_it_back_as_spelled()
    {
        var (service, dbContext) = CreateService(
            nameof(UninstallType_refuses_a_request_cased_differently_and_quotes_it_back_as_spelled));

        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme-agent", "1.0.0", actorUserId, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "acme-agent", "Kitchen agent", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var act = () => service.UninstallTypeAsync(actorUserId, "ACME-Agent", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginTypeHasInstancesException>(
            "the stored row and the requested id name one plugin, so the instance still blocks the uninstall");
        thrown.Which.InstanceNames.Should().ContainSingle().Which.Should().Be("Kitchen agent");
        thrown.Which.PluginTypeId.Should().Be("ACME-Agent",
            "the refusal quotes the id back the way the operator spelled it, so they recognise what they asked for");
    }

    [Fact]
    public async Task UninstallType_leaves_every_record_untouched_when_it_refuses()
    {
        var (service, dbContext) = CreateService(nameof(UninstallType_leaves_every_record_untouched_when_it_refuses));

        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme-agent", "1.0.0", actorUserId, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "acme-agent", "Kitchen agent", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await Assert.ThrowsAsync<PluginTypeHasInstancesException>(
            () => service.UninstallTypeAsync(actorUserId, "acme-agent", CancellationToken.None));

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginInstallations.CountAsync(i => i.PluginTypeId == "acme-agent")).Should().Be(1,
            "a refused uninstall must leave the installation record exactly as it found it");
        (await dbContext.PluginInstances.CountAsync(i => i.PluginTypeId == "acme-agent")).Should().Be(1,
            "the instance that caused the refusal is the one record the refusal must not touch");
    }

    [Fact]
    public async Task UninstallType_refuses_when_the_stored_id_carries_padding_and_names_them_ordered()
    {
        var (service, dbContext) = CreateService(
            nameof(UninstallType_refuses_when_the_stored_id_carries_padding_and_names_them_ordered));

        var zebra = new PluginInstance(Guid.NewGuid(), "acme-agent", "Zebra agent", true, systemClock.UtcNow);
        var alpha = new PluginInstance(Guid.NewGuid(), "acme-agent", "Alpha agent", true, systemClock.UtcNow);
        dbContext.PluginInstances.AddRange(zebra, alpha);

        dbContext.Entry(zebra).Property(pi => pi.PluginTypeId).CurrentValue = "  ACME-Agent  ";
        dbContext.Entry(alpha).Property(pi => pi.PluginTypeId).CurrentValue = "  acme-agent  ";
        await dbContext.SaveAllAsync();

        var act = () => service.UninstallTypeAsync(actorUserId, "acme-agent", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginTypeHasInstancesException>(
            "Postgres has to fold BOTH sides, or a padded stored row hides from the guard entirely");
        thrown.Which.InstanceNames.Should().Equal(["Alpha agent", "Zebra agent"],
            "the ordering is the database's to do, so it is the database that has to be asked for it");
    }

    [Fact]
    public async Task UninstallType_removes_an_installation_stored_padded_and_differently_cased()
    {
        var artifactDeleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var (service, dbContext) = CreateService(
            nameof(UninstallType_removes_an_installation_stored_padded_and_differently_cased),
            artifactDeleter: artifactDeleter);

        var installation = new PluginInstallation(
            Guid.NewGuid(), "acme-agent", "1.0.0", actorUserId, systemClock.UtcNow);
        dbContext.PluginInstallations.Add(installation);

        dbContext.Entry(installation).Property(i => i.PluginTypeId).CurrentValue = "  ACME-Agent  ";
        await dbContext.SaveAllAsync();

        await service.UninstallTypeAsync(actorUserId, "acme-agent", CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginInstallations.CountAsync()).Should().Be(0,
            "Postgres has to fold both sides of the match, or the record survives the uninstall it authorised");
        artifactDeleter.Received(1).TryDeleteInstalledArtifact("acme-agent");
    }
}

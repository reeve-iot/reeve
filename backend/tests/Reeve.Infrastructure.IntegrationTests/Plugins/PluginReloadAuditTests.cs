using System.Text.Json;
using AwesomeAssertions;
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
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginReloadAuditTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly Reeve.Infrastructure.Plugins.Operations.IPluginOperations operations = Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>();
    private readonly IPluginTypeView pluginTypes = Substitute.For<IPluginTypeView>();
    private readonly PluginRegistry registry = new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly IReplicaIdentity replicaIdentity = new ReplicaIdentity(envReplicaId: "test-replica", configuredReplicaId: null);
    private readonly Guid actorUserId = Guid.NewGuid();

    public PluginReloadAuditTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 5, 22, 0, 0, 0, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pluginInstanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
        pluginInstanceManager.IsInstanceRunning(Arg.Any<Guid>()).Returns(true);
        ActorHolds(PermissionCodes.IntegrationsManage);
    }

    private void ActorHolds(params string[] codes) =>
        authorizationService.GetPermissionCodesAsync(actorUserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(codes));

    private (PluginManagementService Service, ReeveDbContext DbContext) CreateService(string testName)
    {
        var dbContext = TestDbContextFactory.Create(testName);
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            dbContext,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var pluginsOptions = new TestOptionsMonitor<PluginsOptions>(new PluginsOptions());
        var service = new PluginManagementService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            operations,
            auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.Context(dbContext),
            replicaIdentity: replicaIdentity,
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),             artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            pluginTypes: pluginTypes,
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager), switches: new RecordingSourceSwitches(), oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(), workloadWrites: new Reeve.Infrastructure.IntegrationTests.Workloads.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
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

    private static IPluginFactory CreateFactory(string typeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        return factory;
    }

    [Fact]
    public async Task Reload_and_instance_responses_use_the_same_unconfigured_process_identity()
    {
        var (service, dbContext) = CreateService(nameof(Reload_and_instance_responses_use_the_same_unconfigured_process_identity));
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Identity Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var reload = await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        var instance = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        reload.ReplicaId.Should().Be(replicaIdentity.ReplicaId);
        instance.ReplicaId.Should().Be(replicaIdentity.ReplicaId);
        reload.ReplicaId.Should().Be(instance.ReplicaId);
    }

    [Fact]
    public async Task A_reload_takes_the_installed_version_first_and_audits_the_version_it_left_and_the_one_it_loaded()
    {
        var (service, dbContext) = CreateService(nameof(A_reload_takes_the_installed_version_first_and_audits_the_version_it_left_and_the_one_it_loaded));
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Version Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        registry.Register(CreateFactory("plugin.test"), "1.0.0");
        pluginTypes.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            registry.Register(CreateFactory("plugin.test"), "1.1.0");
            return Task.CompletedTask;
        });
        string? versionAtReload = null;
        pluginInstanceManager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            versionAtReload = registry.FindRegistered("plugin.test")?.Version;
            return Task.CompletedTask;
        });
        var captured = new List<ApplicationAuditEntry>();
        auditWriter.WriteAsync(Arg.Do<ApplicationAuditEntry>(captured.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        versionAtReload.Should().Be("1.1.0", "the instance starts on what is installed, not on what this process had loaded before");
        var requested = MetadataOf(captured, "plugin.reload.requested");
        requested.GetProperty("instanceId").GetGuid().Should().Be(instanceId);
        requested.GetProperty("version").GetString().Should().Be("1.0.0");
        var completed = MetadataOf(captured, "plugin.reload.completed");
        completed.GetProperty("instanceId").GetGuid().Should().Be(instanceId);
        completed.GetProperty("version").GetString().Should().Be("1.1.0");
        completed.GetProperty("durationMs").GetInt64().Should().BeGreaterThanOrEqualTo(0);
    }

    private static JsonElement MetadataOf(IEnumerable<ApplicationAuditEntry> entries, string action) =>
        JsonSerializer.SerializeToElement(entries.Should().ContainSingle(entry => entry.Action == action).Subject.Metadata);
}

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
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Changes;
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
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Plugins.Operations;

using Reeve.Infrastructure.IntegrationTests.BusinessEvents;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginManagementServiceTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly InMemoryPluginOperations operations = new();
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
        ActorHolds(PermissionCodes.IntegrationsManage);
    }

    private void ActorHolds(params string[] codes) =>
        authorizationService.GetPermissionCodesAsync(actorUserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(codes));

    private (PluginManagementService Service, ReeveDbContext DbContext) CreateService(
        string testName,
        IReadOnlyDictionary<string, IPluginFactory>? factories = null,
        IReadOnlySet<string>? instancelessPluginTypeIds = null,
        bool freshDatabase = true,
        IEnumerable<Reeve.Application.Secrets.ISecretProvider>? secretProviders = null,
        IAuditWriter? audit = null,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? enforcer = null,
        IChangeChannel? changes = null,
        Func<ReeveDbContext, IAuditWriter>? auditOn = null,
        Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory? issueRegistries = null)
    {
        var dbContext = WatchedDbContext.Create(testName, changes ?? Substitute.For<IChangeChannel>(), freshDatabase);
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
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry(secretProviders ?? []),
            pluginInstanceManager,
            operations,
            auditOn?.Invoke(dbContext) ?? audit ?? auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.Context(dbContext),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: new ActivePluginUpdates(Reeve.Workloads.Testing.HostModuleStore.Context(dbContext), activeIntents),
            consentEnforcer: enforcer,
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),             artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager), oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(issueRegistries), workloadWrites: new Reeve.Infrastructure.Workloads.Consent.WorkloadWriteTransaction(
                dbContext,
                new Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext(
                    new DbContextOptionsBuilder<Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext>()
                        .UseNpgsql(dbContext.Database.GetConnectionString()).Options,
                    new Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsStoreOptions()),
                NullLogger<Reeve.Infrastructure.Workloads.Consent.WorkloadWriteTransaction>.Instance), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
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

    [Theory]
    [InlineData(PluginOperationKind.Install)]
    [InlineData(PluginOperationKind.Update)]
    [InlineData(PluginOperationKind.Uninstall)]
    public async Task Creating_and_deleting_an_instance_is_refused_until_the_open_operation_of_its_type_has_ended(
        PluginOperationKind kind)
    {
        var (service, dbContext) = CreateService(
            nameof(Creating_and_deleting_an_instance_is_refused_until_the_open_operation_of_its_type_has_ended) + kind,
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") });
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Existing", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        activeIntents.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        var request = new CreatePluginInstanceRequest("plugin.test", "New", false, new Dictionary<string, string> { ["host"] = "h" });
        await operations.BeginAsync(new PluginOperationStart(
            PluginOperationKind.Update, "plugin.other", null, null, null, actorUserId), CancellationToken.None);
        var open = await operations.BeginAsync(
            new PluginOperationStart(kind, "plugin.test", null, null, null, actorUserId), CancellationToken.None);

        var create = () => service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        var delete = () => service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await create.Should().ThrowAsync<PluginUpdateInProgressException>()).Which.IntentId.Should().BeNull();
        (await delete.Should().ThrowAsync<PluginUpdateInProgressException>()).Which.IntentId.Should().BeNull();
        var kept = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.PluginTypeId == "plugin.test");
        kept.Id.Should().Be(instanceId);
        kept.IsDeleting.Should().BeFalse();
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());

        await operations.DoneAsync(open.Id, CancellationToken.None);
        await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);
        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.PluginTypeId == "plugin.test"))
            .DisplayName.Should().Be("New", "an operation of another plugin type never stood in the way");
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

        var instanceOperations = new (string Name, Func<Task> Invoke)[]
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

        foreach (var (name, invoke) in instanceOperations)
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
    public async Task A_plugin_with_the_id_of_an_application_type_gets_no_instance()
    {
        var factory = CreateFactory("matter-bridge");
        var factories = new Dictionary<string, IPluginFactory> { ["matter-bridge"] = factory };
        var (service, dbContext) = CreateService(nameof(A_plugin_with_the_id_of_an_application_type_gets_no_instance), factories);
        var request = new CreatePluginInstanceRequest("matter-bridge", "Bridge", true, new Dictionary<string, string>());

        var action = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        (await action.Should().ThrowAsync<Reeve.Infrastructure.Applications.ApplicationRefusedException>())
            .Which.Code.Should().Be(Reeve.Infrastructure.Applications.ApplicationRefusedException.Invalid);
        (await dbContext.PluginInstances.AnyAsync(instance => instance.PluginTypeId == "matter-bridge")).Should().BeFalse();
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
    public async Task CreateInstanceAsync_treats_a_request_spelled_in_another_case_as_an_unknown_type()
    {
        var factory = CreateFactory("plugin.case");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.case"] = factory };
        var (service, dbContext) = CreateService(nameof(CreateInstanceAsync_treats_a_request_spelled_in_another_case_as_an_unknown_type), factories);

        var request = new CreatePluginInstanceRequest("PLUGIN.Case", "Odd Spelling", false, new Dictionary<string, string> { ["host"] = "localhost" });

        var refused = async () => await service.CreateInstanceAsync(actorUserId, request, CancellationToken.None);

        (await refused.Should().ThrowAsync<PluginTypeNotFoundException>()).Which.Message.Should().Contain("PLUGIN.Case");
        dbContext.PluginInstances.Should().NotContain(instance => instance.DisplayName == "Odd Spelling");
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(result.Id, Arg.Any<CancellationToken>());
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

        result.Config.Should().ContainKey("apiKey").WhoseValue.Should().Be("***");
        result.Config.Should().ContainKey("host").WhoseValue.Should().Be("localhost");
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(created.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(created.Id, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(created.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateInstanceAsync_enabling_answers_once_the_instance_manager_saw_it_start_like_a_create_or_an_enable()
    {
        var factory = CreateFactory("plugin.test");
        var (service, _) = CreateService(
            nameof(UpdateInstanceAsync_enabling_answers_once_the_instance_manager_saw_it_start_like_a_create_or_an_enable),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory });
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Adapter", false, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pluginInstanceManager.WhenStartedAsync(created.Id, "plugin.test", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            asked.TrySetResult();
            return started.Task;
        });

        var update = service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Adapter", true, new Dictionary<string, string> { ["host"] = "h" }),
            CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var answeredBeforeTheStart = update.IsCompleted;
        started.SetResult();
        await update.WaitAsync(TimeSpan.FromSeconds(30));

        answeredBeforeTheStart.Should().BeFalse();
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
    public async Task An_update_that_extends_the_mask_is_refused_and_keeps_the_stored_secret()
    {
        var factory = CreateFactory("plugin.test", hasSensitiveFields: true);
        var (service, dbContext) = CreateService(nameof(An_update_that_extends_the_mask_is_refused_and_keeps_the_stored_secret),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory });
        var created = await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Secure", false,
                new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "first-key" }),
            CancellationToken.None);

        var act = () => service.UpdateInstanceAsync(actorUserId, created.Id,
            new UpdatePluginInstanceRequest("Secure", false,
                new Dictionary<string, string> { ["host"] = "h1", ["apiKey"] = "***\nsecond-key" }),
            CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'apiKey'*");
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        (await store.GetInstanceConfigAsync(created.Id))["apiKey"].Should().Be("first-key");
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

        created.Config.Should().ContainKey("pin").WhoseValue.Should().Be("***");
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
        read.Config.Should().ContainKey("apiKey").WhoseValue.Should().Be("***");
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

        read.Config.Should().ContainKey("Password").WhoseValue.Should().Be("***");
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

        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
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

        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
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
    public async Task DeleteInstanceAsync_keeps_the_instance_when_its_settings_cannot_be_deleted()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_keeps_the_instance_when_its_settings_cannot_be_deleted));
        var instanceId = await SeedInstanceWithSettingsAsync(dbContext);
        await RefusingTrigger.RefuseAsync(dbContext, "DELETE", "integration.integration_settings");

        await RefusingTrigger.ShouldBeRefusedAsync(() => service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None));

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginInstances.AnyAsync(instance => instance.Id == instanceId)).Should().BeTrue();
        (await dbContext.IntegrationSettings.AnyAsync(setting => setting.IntegrationKey == instanceId.ToString("N"))).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteInstanceAsync_removes_the_settings_of_the_instance()
    {
        var (service, dbContext) = CreateService(nameof(DeleteInstanceAsync_removes_the_settings_of_the_instance));
        var instanceId = await SeedInstanceWithSettingsAsync(dbContext);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginInstances.AnyAsync(instance => instance.Id == instanceId)).Should().BeFalse();
        (await dbContext.IntegrationSettings.AnyAsync(setting => setting.IntegrationKey == instanceId.ToString("N"))).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_instance_whose_tokens_cannot_be_stored_is_not_created()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(nameof(A_new_instance_whose_tokens_cannot_be_stored_is_not_created), factories);
        var settingsBefore = await dbContext.IntegrationSettings.CountAsync();
        await RefusingTrigger.RefuseAsync(dbContext, "INSERT", "integration.oauth_client_tokens");

        await RefusingTrigger.ShouldBeRefusedAsync(() => service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Signed in", true, new Dictionary<string, string> { ["host"] = "printer.example.com" }),
            CancellationToken.None, oauthTokens: SignInTokens()));

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginInstances.AnyAsync(instance => instance.PluginTypeId == "plugin.test")).Should().BeFalse();
        (await dbContext.IntegrationSettings.CountAsync()).Should().Be(settingsBefore);
    }

    [Fact]
    public async Task A_new_instance_has_its_tokens_stored_when_the_start_is_awaited()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var testName = nameof(A_new_instance_has_its_tokens_stored_when_the_start_is_awaited);
        var (service, _) = CreateService(testName, factories);
        var storedAtStart = new List<string>();
        pluginInstanceManager.WhenStartedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await using var observer = WatchedDbContext.Create(testName, Substitute.For<IChangeChannel>(), ensureFresh: false);
                var instanceId = call.Arg<Guid>();
                storedAtStart.AddRange(await observer.OAuthClientTokens
                    .Where(token => token.PluginInstanceId == instanceId)
                    .Select(token => token.ScopeSpaceSeparated)
                    .ToListAsync());
            });

        await service.CreateInstanceAsync(actorUserId,
            new CreatePluginInstanceRequest("plugin.test", "Signed in", true, new Dictionary<string, string> { ["host"] = "printer.example.com" }),
            CancellationToken.None, oauthTokens: SignInTokens());

        storedAtStart.Should().Equal("signed-in-again");
    }

    [Theory]
    [InlineData("INSERT OR UPDATE", "integration.oauth_client_tokens")]
    [InlineData("UPDATE OF \"RequiresReauth\"", "integration.plugin_instances")]
    public async Task An_update_that_cannot_store_the_whole_sign_in_changes_nothing(string operation, string table)
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var registries = Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>();
        var registry = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        registries.Create(Arg.Any<Guid>()).Returns(registry);
        var (service, dbContext) = CreateService($"{nameof(An_update_that_cannot_store_the_whole_sign_in_changes_nothing)}{table.Split('.')[^1]}",
            factories, auditOn: StoredAudit, issueRegistries: registries);
        var instanceId = await SeedFlaggedInstanceAsync(dbContext);
        await RefusingTrigger.RefuseAsync(dbContext, operation, table);

        await RefusingTrigger.ShouldBeRefusedAsync(() => service.UpdateInstanceAsync(actorUserId, instanceId,
            new UpdatePluginInstanceRequest("Renamed", true, new Dictionary<string, string> { ["host"] = "new.example.com" }),
            CancellationToken.None, oauthTokens: SignInTokens()));

        dbContext.ChangeTracker.Clear();
        var instance = await dbContext.PluginInstances.SingleAsync(row => row.Id == instanceId);
        instance.DisplayName.Should().Be("Instance");
        instance.RequiresReauth.Should().BeTrue();
        (await dbContext.OAuthClientTokens.AnyAsync(token => token.PluginInstanceId == instanceId)).Should().BeFalse();
        (await dbContext.AuditEntries.AnyAsync(entry => entry.EventType == "plugin.oauth.reauth_cleared")).Should().BeFalse();
        await registry.DidNotReceive().ClearIssueAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_with_new_tokens_stores_them_and_clears_the_sign_in_alert_before_it_awaits_the_start()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var registries = Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>();
        var registry = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        registries.Create(Arg.Any<Guid>()).Returns(registry);
        var alertCleared = false;
        registry.ClearIssueAsync(Reeve.Infrastructure.Plugins.OAuth.OAuthReauthAlert.Code, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                alertCleared = true;
                return Task.CompletedTask;
            });
        var testName = nameof(An_update_with_new_tokens_stores_them_and_clears_the_sign_in_alert_before_it_awaits_the_start);
        var (service, dbContext) = CreateService(testName, factories, auditOn: StoredAudit, issueRegistries: registries);
        var instanceId = await SeedFlaggedInstanceAsync(dbContext);
        (string? Scope, bool Flagged, int Cleared, bool AlertCleared) atStart = default;
        pluginInstanceManager.WhenStartedAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var observer = WatchedDbContext.Create(testName, Substitute.For<IChangeChannel>(), ensureFresh: false);
                atStart = (
                    await observer.OAuthClientTokens.Where(token => token.PluginInstanceId == instanceId)
                        .Select(token => token.ScopeSpaceSeparated).SingleOrDefaultAsync(),
                    await observer.PluginInstances.Where(row => row.Id == instanceId).Select(row => row.RequiresReauth).SingleAsync(),
                    await observer.AuditEntries.CountAsync(entry => entry.EventType == "plugin.oauth.reauth_cleared"),
                    alertCleared);
            });

        await service.UpdateInstanceAsync(actorUserId, instanceId,
            new UpdatePluginInstanceRequest("Instance", true, new Dictionary<string, string> { ["host"] = "printer.example.com" }),
            CancellationToken.None, oauthTokens: SignInTokens());

        atStart.Should().Be(("signed-in-again", false, 1, true));
    }

    private static OAuthClientTokenSet SignInTokens() =>
        new("access-new", "refresh-new", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), "signed-in-again");

    private IAuditWriter StoredAudit(ReeveDbContext dbContext) =>
        new Reeve.Infrastructure.Auditing.AuditWriter(dbContext, systemClock, NullLogger<Reeve.Infrastructure.Auditing.AuditWriter>.Instance);

    private async Task<Guid> SeedFlaggedInstanceAsync(ReeveDbContext dbContext)
    {
        var instanceId = Guid.NewGuid();
        var instance = new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow);
        instance.SetRequiresReauth(true, systemClock.UtcNow);
        dbContext.PluginInstances.Add(instance);
        await dbContext.SaveAllAsync();
        return instanceId;
    }

    private async Task<Guid> SeedInstanceWithSettingsAsync(ReeveDbContext dbContext)
    {
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        await Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory
            .Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance)
            .SaveInstanceConfigAsync(instanceId, new Dictionary<string, string> { ["host"] = "printer.example.com" }, [], systemClock.UtcNow);
        return instanceId;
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
    public async Task Removing_the_last_instance_of_a_type_that_is_not_installed_keeps_its_placement()
    {
        var (service, dbContext) = CreateService(nameof(Removing_the_last_instance_of_a_type_that_is_not_installed_keeps_its_placement));

        var instanceId = Guid.NewGuid();
        dbContext.PluginPools.Add(new PluginPool("edge", "Edge", "hash", systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.assigned", "Instance", true, systemClock.UtcNow));
        dbContext.PluginPoolAssignments.Add(new PluginPoolAssignment("plugin.assigned", "edge", systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        (await dbContext.PluginPoolAssignments.AsNoTracking().CountAsync(a => a.PluginTypeId == "plugin.assigned" && a.PoolId == "edge"))
            .Should().Be(1);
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
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, instanceId);

        var deviceId = logicalDevice.Id;
        dbContext.LogicalDevices.Any(d => d.Id == deviceId).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_the_last_instance_leaves_the_installation_alone()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var (service, dbContext) = CreateService(
            nameof(Deleting_the_last_instance_leaves_the_installation_alone),
            factories,
            instancelessPluginTypeIds: new HashSet<string> { "plugin.test" });
        var instance = new PluginInstance(Guid.NewGuid(), "plugin.test", "Only", true, DateTimeOffset.UnixEpoch);
        dbContext.PluginInstances.Add(instance);
        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "plugin.test", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await dbContext.SaveChangesAsync();

        await service.DeleteInstanceAsync(actorUserId, instance.Id, CancellationToken.None);
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, instance.Id);

        (await dbContext.PluginInstallations.CountAsync()).Should().Be(1, "deleting the last instance is not an uninstall");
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
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_true_on_an_enabled_row_announces_the_plugins_and_restarts_nothing()
    {
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = CreateFactory("plugin.test") };
        var changes = Substitute.For<IChangeChannel>();
        var (service, dbContext) = CreateService(
            nameof(SetEnabledAsync_true_on_an_enabled_row_announces_the_plugins_and_restarts_nothing), factories, changes: changes);
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        changes.ClearReceivedCalls();

        await service.SetEnabledAsync(actorUserId, instanceId, true, CancellationToken.None);

        await changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Plugins)), Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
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
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, created.Id);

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
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, writer.Id);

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
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, writer.Id);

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
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, owner.Id);

        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == deviceId)).Should().BeFalse();
        (await dbContext.DeviceCloudExposures.AsNoTracking().AnyAsync(e => e.LogicalDeviceId == deviceId)).Should().BeFalse();
    }

    [Fact]
    public async Task GetInstancesAsync_surfaces_the_rejection_reason()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(GetInstancesAsync_surfaces_the_rejection_reason), factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Rejected Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        pluginInstanceManager.GetHostUpgradeRequired(instanceId).Returns((string?)null);
        pluginInstanceManager.GetArtifactRejected(instanceId).Returns("echo_mismatch");

        var result = await service.GetInstancesAsync(actorUserId, CancellationToken.None);

        var mapped = result.Should().ContainSingle(i => i.Id == instanceId).Subject;
        mapped.ArtifactRejectedReason.Should().Be("echo_mismatch",
            "the refusal names the check the operator must act on, so it must reach the instance badge");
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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new ActionFlowLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new ViewLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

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
    public async Task GetNavigationEntriesAsync_refuses_a_caller_without_an_integrations_permission()
    {
        var (service, _) = CreateService(nameof(GetNavigationEntriesAsync_refuses_a_caller_without_an_integrations_permission));
        ActorHolds();
        authorizationService
            .EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsView, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("denied"));

        var act = async () => await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task GetNavigationEntriesAsync_offers_no_entries_to_a_viewer()
    {
        var factory = CreateFactory("plugin.nav");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.nav"] = factory };
        var (service, dbContext) = CreateService(nameof(GetNavigationEntriesAsync_offers_no_entries_to_a_viewer), factories);
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.nav", "Nav Instance", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new NavLivePlugin());
        ActorHolds(PermissionCodes.IntegrationsView);

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty();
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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new NavLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new NavLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceA).Returns(new NavLivePlugin());
        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceB).Returns(new NavLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(badId).Returns(new ThrowingViewLivePlugin());
        pluginInstanceManager.GetLoadedOrRemotePlugin(goodId).Returns(new ViewLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new ThrowingActionFlowLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(badId).Returns(new ThrowingNavLivePlugin());
        pluginInstanceManager.GetLoadedOrRemotePlugin(goodId).Returns(new NavLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new DanglingNavLivePlugin());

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

        pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId).Returns(new NavOnlyLivePlugin());

        var result = await service.GetNavigationEntriesAsync(actorUserId, CancellationToken.None);

        result.Should().BeEmpty("a nav provider that exposes no views can have no renderable view target");
    }

    [Fact]
    public async Task UninstallType_treats_a_request_cased_differently_as_an_unknown_type_and_removes_nothing()
    {
        var (service, dbContext) = CreateService(
            nameof(UninstallType_treats_a_request_cased_differently_as_an_unknown_type_and_removes_nothing));

        dbContext.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme-agent", "1.0.0", actorUserId, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "acme-agent", "Kitchen agent", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var installationsBefore = await dbContext.PluginInstallations.AsNoTracking().CountAsync();
        var instancesBefore = await dbContext.PluginInstances.AsNoTracking().CountAsync();

        var act = () => service.UninstallTypeAsync(actorUserId, "ACME-Agent", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginTypeNotFoundException>(
            "a plugin type id is canonical, so an id in another case names no installed plugin type");
        thrown.Which.Message.Should().Contain("ACME-Agent");
        (await dbContext.PluginInstallations.AsNoTracking().CountAsync()).Should().Be(installationsBefore);
        (await dbContext.PluginInstances.AsNoTracking().CountAsync()).Should().Be(instancesBefore);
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

}

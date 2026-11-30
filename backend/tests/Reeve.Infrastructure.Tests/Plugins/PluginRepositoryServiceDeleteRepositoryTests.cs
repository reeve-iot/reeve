using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceDeleteRepositoryTests : IDisposable
{
    private const string PluginType = "matter";
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid intentId = Guid.NewGuid();

    public PluginRepositoryServiceDeleteRepositoryTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        db.PluginRepositories.Add(new PluginRepository(
            repoId, "registry.example/reeve/reeve-plugin-matter", "Matter", null, true, PluginRepositoryProvider.Oci,
            actorId, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(repoId, PluginType, "2.0.0", actorId, Now));
        db.PluginInstances.Add(new PluginInstance(instanceId, " Matter", "Matter", true, Now));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private WorkloadsDbContext Workloads => db.Workloads();

    private void SeedModule(string moduleId, string sourceKey)
    {
        Workloads.WorkloadGroups.Add(WorkloadGroup.Record(moduleId, sourceKey, "2.0.0", DateTimeOffset.UnixEpoch));
        Workloads.SaveChanges();
    }

    private void SeedWorkloadRow(Guid instance, string moduleId, string workloadId = "controller")
    {
        Workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), instance, moduleId, workloadId, Now));
        Workloads.SaveChanges();
    }

    private WorkloadUpdateIntent SeedIntent(Guid instance, Guid id)
    {
        var intent = WorkloadUpdateIntent.Create(id, instance, "2.0.0", "2.1.0", Now);
        Workloads.WorkloadUpdateIntents.Add(intent);
        Workloads.SaveChanges();
        return intent;
    }

    private void UpdateInProgress(string moduleId = PluginType)
    {
        SeedWorkloadRow(instanceId, moduleId);
        SeedIntent(instanceId, intentId);
    }

    private Task DeleteAsync() => CreateService().DeleteRepositoryAsync(actorId, repoId);

    private Task<bool> RepositoryExistsAsync() => db.PluginRepositories.AsNoTracking().AnyAsync(r => r.Id == repoId);

    [Fact]
    public async Task Deleting_a_repository_an_active_updates_module_names_as_its_source_is_refused_naming_the_update()
    {
        SeedModule(PluginType, repoId.ToString());
        UpdateInProgress();

        var refusal = (await FluentActions.Awaiting(DeleteAsync).Should().ThrowAsync<PluginUpdateInProgressException>()).Which;

        refusal.IntentId.Should().Be(intentId);
        refusal.Message.Should().Contain(repoId.ToString()).And.Contain(intentId.ToString());
        (await RepositoryExistsAsync()).Should().BeTrue();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Deleting_a_repository_whose_modules_have_no_active_update_deletes_it()
    {
        SeedModule(PluginType, repoId.ToString());

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_a_repository_audits_the_auto_update_subscriptions_it_retires()
    {
        var following = new PluginAutoUpdateSubscription(Guid.NewGuid(), PluginType, repoId, "2.0.0", PluginAutoUpdateMode.FollowLatestMinor, Now);
        following.SetPendingApproval("2.1.0", "[]", Now);
        db.PluginAutoUpdateSubscriptions.Add(following);
        db.PluginAutoUpdateSubscriptions.Add(
            new PluginAutoUpdateSubscription(Guid.NewGuid(), "zwave", repoId, "1.0.0", PluginAutoUpdateMode.None, Now));
        db.SaveChanges();

        await DeleteAsync();

        var retired = await db.AuditEntries.AsNoTracking().Where(e => e.EventType == "plugin.autoupdate.unsubscribed").ToListAsync();
        retired.Should().ContainSingle("only the subscription that was following the repository stops")
            .Which.MetadataJson.Should().Contain(RetiredAutoUpdateSubscriptions.RepositoryRemovedReason).And.Contain("2.1.0");
        retired[0].UserId.Should().Be(actorId);
    }

    [Fact]
    public async Task A_module_from_another_repository_does_not_block_the_delete()
    {
        SeedModule(PluginType, Guid.NewGuid().ToString());
        UpdateInProgress();

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_module_sourced_here_blocks_the_delete_although_no_installation_names_this_repository()
    {
        db.PluginInstallations.RemoveRange(db.PluginInstallations);
        db.SaveChanges();
        SeedModule("zwave", repoId.ToString());
        UpdateInProgress("zwave");

        var refusal = (await FluentActions.Awaiting(DeleteAsync).Should().ThrowAsync<PluginUpdateInProgressException>()).Which;

        refusal.IntentId.Should().Be(intentId);
        (await RepositoryExistsAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_whose_instance_has_no_workload_rows_does_not_block_the_delete()
    {
        SeedModule(PluginType, repoId.ToString());
        SeedIntent(instanceId, intentId);

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_that_has_ended_does_not_block_the_delete()
    {
        SeedModule(PluginType, repoId.ToString());
        SeedWorkloadRow(instanceId, PluginType);
        var intent = SeedIntent(instanceId, intentId);
        intent.Fail("health gate timed out", Now);
        intent.MarkRollbackFailed("rollback timed out", Now);
        Workloads.SaveChanges();

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_of_an_instance_loaded_from_another_repository_does_not_block_the_delete()
    {
        var otherInstance = Guid.NewGuid();
        SeedModule(PluginType, repoId.ToString());
        SeedModule("zwave", Guid.NewGuid().ToString());
        SeedWorkloadRow(instanceId, PluginType);
        SeedWorkloadRow(otherInstance, "zwave");
        SeedIntent(otherInstance, intentId);

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_module_id_in_another_case_and_a_source_in_another_format_still_block_the_delete()
    {
        SeedModule("Matter", repoId.ToString("B").ToUpperInvariant());
        UpdateInProgress("MATTER");

        var refusal = (await FluentActions.Awaiting(DeleteAsync).Should().ThrowAsync<PluginUpdateInProgressException>()).Which;

        refusal.IntentId.Should().Be(intentId);
    }

    [Fact]
    public async Task Only_the_first_workload_row_names_the_instances_module()
    {
        SeedModule(PluginType, repoId.ToString());
        SeedModule("zwave", Guid.NewGuid().ToString());
        SeedWorkloadRow(instanceId, "zwave", "a-first");
        SeedWorkloadRow(instanceId, PluginType, "b-second");
        SeedIntent(instanceId, intentId);

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_a_repository_a_declared_index_owns_is_refused_while_any_other_repository_deletes()
    {
        var declared = Reeve.Infrastructure.Tests.Repositories.DeclaredIndexes.Index("acme");
        var owned = await db.PluginRepositories.SingleAsync();
        owned.SetOwnerIndex(declared.Id);
        await db.SaveChangesAsync();
        var service = CreateService(new Reeve.Infrastructure.Tests.Repositories.DeclaredIndexes(declared));

        var refusal = () => service.DeleteRepositoryAsync(actorId, repoId);

        (await refusal.Should().ThrowAsync<Reeve.Application.Configuration.FeatureManagedException>())
            .Which.Feature.Should().Be(Reeve.Application.Configuration.FeatureKeys.Indexes);
        (await RepositoryExistsAsync()).Should().BeTrue();

        owned.SetOwnerIndex(Guid.NewGuid());
        await db.SaveChangesAsync();
        await service.DeleteRepositoryAsync(actorId, repoId);
        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_type_with_no_module_row_does_not_block_the_delete()
    {
        UpdateInProgress();

        await DeleteAsync();

        (await RepositoryExistsAsync()).Should().BeFalse();
    }

    private PluginRepositoryService CreateService(Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>? indexes = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<IOciArtifactClient>(),
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            activeUpdates: new ActivePluginUpdates(
                Workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(Workloads))),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            indexesConfig: indexes ?? NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class OperatorNetworkInstallRig : IDisposable
{
    public const string PluginTypeId = "my-plugin";
    public const string Version = "1.0.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadRows =
        Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public OperatorNetworkInstallRig(WorkloadProviderId provider)
    {
        Network = new NetworkAttachmentRig(provider);
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(
                new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove }));
        Enumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadNetworkAttachmentListResponse { Provider = provider });
        workloadRows.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>>([]));
    }

    public Guid ActorId { get; } = Guid.NewGuid();

    public Guid RepositoryId { get; } = Guid.NewGuid();

    public NetworkAttachmentRig Network { get; }

    public Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator Evaluator { get; } =
        Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>();

    public Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService Enumeration { get; } =
        Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>();

    public void Dispose() => db.Dispose();

    public void SeedRelease(string manifestJson)
    {
        db.PluginRepositories.Add(new PluginRepository(
            RepositoryId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, ActorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), RepositoryId, Version, DateTimeOffset.UnixEpoch, manifestJson,
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{Version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    public PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        var consentStore = Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            consentStore,
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            clock,
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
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
            workloadRows,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Evaluator,
            Enumeration,
            NetworkAttachmentRig.Builder(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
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
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            workloadOrchestratorSettings: Network.Settings);
    }

}

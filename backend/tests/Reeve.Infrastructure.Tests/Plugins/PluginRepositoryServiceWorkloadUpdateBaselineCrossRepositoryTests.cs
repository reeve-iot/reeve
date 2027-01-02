using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadUpdateBaselineCrossRepositoryTests : IDisposable
{
    private const string PluginTypeId = "cross-repo-agent";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "2.0.0";
    private const string DllAssetName = "CrossRepoAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IWorkloadInstanceRepository workloadInstanceRepository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid installingRepoId = Guid.NewGuid();
    private readonly Guid originRepoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Cross Repo Agent",
      "dllAssetName": "{{DllAssetName}}",
      "declared": {{PluginFixtureEntry.DeclaredSection}},
      "minSdkVersion": "1.0.0",
      "sha256": "{{PluginFixtureEntry.Sha256}}",
      "permissions": ["workloads.deploy"],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/cross-repo/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    public PluginRepositoryServiceWorkloadUpdateBaselineCrossRepositoryTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
        TestPoolRows.AddDefault(db);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
    }

    public void Dispose()
    {
        db.Dispose();
    }

    private static byte[] BuildTarWithRealAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var realAssemblyPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(realAssemblyPath);
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private void SeedTypeInstalledFromADifferentRepository()
    {
        db.PluginRepositories.Add(new PluginRepository(
            originRepoId, $"{OciHost}/reeve-plugins/origin-{PluginTypeId}", "Cross Repo Agent (origin)", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositories.Add(new PluginRepository(
            installingRepoId, $"{OciHost}/reeve-plugins/mirror-{PluginTypeId}", "Cross Repo Agent (mirror)", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), installingRepoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-plugins/mirror-{PluginTypeId}:{NewVersion}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Cross Repo Agent", isEnabled: true, DateTimeOffset.UnixEpoch));

        db.PluginInstallations.Add(new PluginInstallation(
            originRepoId, PluginTypeId, OldVersion, actorId, DateTimeOffset.UnixEpoch));

        db.SaveChanges();

        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(new[]
            {
                WorkloadInstance.Create(Guid.NewGuid(), instanceId, "agent", "single-node", DateTimeOffset.UnixEpoch),
            }));
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            ContainerUpdateFakes.StartingInitiator(),
            workloadInstanceRepository,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: ContainerUpdateFakes.Requirements(),
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private InstallPluginFromRepositoryRequest UpdateRequest() =>
        new(NewVersion, "Cross Repo Agent", AcknowledgedAnomalies: new[] { "unsigned_install", PluginAnomalyCodes.SourceRepositoryChanged },
            InstanceId: instanceId);

    [Fact]
    public async Task An_update_from_a_different_repository_than_the_one_it_was_installed_from_is_still_intercepted()
    {
        SeedTypeInstalledFromADifferentRepository();

        await CreateService().InstallAsync(actorId, installingRepoId, UpdateRequest(), cancellationToken: CancellationToken.None);

        (await db.PluginOperations.AsNoTracking().SingleAsync()).Candidate!.Version.Should().Be(NewVersion);
        (await db.PluginInstallations.AsNoTracking().Where(i => i.RepositoryId == installingRepoId).AnyAsync())
            .Should().BeFalse(
                "an intercepted update must not create/bump an installation row for the installing repository — " +
                "only the ORIGIN repository's row speaks for this type, and only the orchestrator updates it, later");

        var originInstallation = await db.PluginInstallations.AsNoTracking()
            .SingleAsync(i => i.RepositoryId == originRepoId && i.PluginTypeId == PluginTypeId);
        originInstallation.InstalledVersion.Should().Be(OldVersion,
            "the origin repository's record must stay at the old version too — the bump is deferred to the " +
            "orchestrator's SwappingModule commit, not applied in place here");
    }
}

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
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
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadUpdateInterceptCallerTests : IDisposable
{
    private const string PluginTypeId = "seam-probe-agent";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "2.0.0";
    private const string DllAssetName = "SeamProbeAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IWorkloadUpdateInitiator workloadUpdateInitiator = Substitute.For<IWorkloadUpdateInitiator>();
    private readonly IWorkloadInstanceRepository workloadInstanceRepository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Seam Probe Agent",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/seam/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    public PluginRepositoryServiceWorkloadUpdateInterceptCallerTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-intercept-caller-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));

        workloadUpdateInitiator.InitiateAsync(
                Arg.Any<Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadUpdateInitiationResult.Started(Guid.NewGuid())));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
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

    private void SeedInstanceWithRecordButNoGrant()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugins/{PluginTypeId}", "Seam Probe Agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-plugins/{PluginTypeId}:{NewVersion}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Seam Probe Agent", isEnabled: true, DateTimeOffset.UnixEpoch));

        db.PluginInstallations.Add(new PluginInstallation(
            repoId, PluginTypeId, OldVersion, actorId, DateTimeOffset.UnixEpoch));

        db.SaveChanges();

        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(new[]
            {
                WorkloadInstance.Create(Guid.NewGuid(), instanceId, "agent", "single-node", DateTimeOffset.UnixEpoch),
            }));
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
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
            workloadUpdateInitiator,
            workloadInstanceRepository,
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
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private InstallPluginFromRepositoryRequest UpdateRequest() =>
        new(NewVersion, "Seam Probe Agent", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    [Fact]
    public async Task A_deployment_update_with_no_grant_but_a_surviving_record_is_still_intercepted()
    {
        SeedInstanceWithRecordButNoGrant();

        var thrown = await Record.ExceptionAsync(
            () => CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None));

        thrown.Should().BeOfType<InvalidOperationException>(
                "the ONLY way to reach a relational-only EF call in this harness is from inside the workload-update " +
                "intercept branch — every earlier gate (manifest/host/feasibility/consent/network) must have passed")
            .Which.StackTrace.Should().Contain(nameof(PluginRepositoryService.IncrementInstallCountAsync),
                "the failure must originate from the intercept branch's unguarded install-count bump, not some " +
                "unrelated fault, or this proves nothing about interception");

        var installation = await db.PluginInstallations.AsNoTracking()
            .SingleAsync(i => i.RepositoryId == repoId && i.PluginTypeId == PluginTypeId);
        installation.InstalledVersion.Should().Be(OldVersion,
            "an intercepted update must not bump the record in place — only the orchestrator does that, later");
    }
}

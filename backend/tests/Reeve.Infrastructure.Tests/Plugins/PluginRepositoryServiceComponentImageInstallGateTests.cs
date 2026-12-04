using System;
using System.Collections.Generic;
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
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceComponentImageInstallGateTests : IDisposable
{
    private const string PluginTypeId = "acme-agent";
    private const string Version = "1.0.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid externalRepoId = Guid.NewGuid();

    private static readonly string ComponentImageManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "Acme Agent",
      "dllAssetName": "AcmeAgent.dll",
      "sha256": "{{Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "component": "discovery-host" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private static readonly string ExternalRefManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "Acme Agent",
      "dllAssetName": "AcmeAgent.dll",
      "sha256": "{{Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/acme/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    public PluginRepositoryServiceComponentImageInstallGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(
                new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove }));
    }

    public void Dispose() => db.Dispose();

    private void SeedExternalRelease(string manifestJson)
    {
        db.PluginRepositories.Add(new PluginRepository(
            externalRepoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "Acme Agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), externalRepoId, Version, DateTimeOffset.UnixEpoch, manifestJson,
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{Version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private PluginRepositoryService CreateService(string? pluginsRoot = null)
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
            auditWriter,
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

    private static InstallPluginFromRepositoryRequest Request() => new(Version, "Acme Agent");

    [Fact]
    public async Task Install_of_an_EXTERNAL_release_declaring_image_component_is_rejected_invalid_manifest()
    {
        SeedExternalRelease(ComponentImageManifestJson);

        var act = () => CreateService().InstallAsync(actorId, externalRepoId, Request(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "image.component is reserved for bundled product workloads — an external plugin declaring it must be rejected at install");
        ex.Which.Reason.Should().Be("invalid_manifest");

        (await db.PluginInstallations.CountAsync()).Should().Be(0, "a rejected install must leave no installation record");
        (await db.PluginGrants.CountAsync()).Should().Be(0, "a rejected install must grant nothing");
    }

    [Fact]
    public async Task Install_of_an_EXTERNAL_release_pinning_ref_plus_digest_proceeds_PAST_the_origin_gate()
    {
        SeedExternalRelease(ExternalRefManifestJson);

        var act = () => CreateService().InstallAsync(actorId, externalRepoId, Request(), CancellationToken.None);

        var thrown = await Record.ExceptionAsync(act);
        thrown.Should().NotBeNull("the un-stubbed download seam fails — but that proves execution PASSED the origin gate");
        if (thrown is PluginInstallFailedException installFailure)
        {
            installFailure.Reason.Should().NotBe("invalid_manifest",
                "a ref+digest external deployment must clear the origin gate; any failure must come from a LATER step");
        }
    }

    [Fact]
    public async Task An_install_of_a_release_whose_declaration_has_a_problem_is_refused()
    {
        SeedExternalRelease(ExternalRefManifestJson.Replace("\"pluginTypeId\"", "\"declared\": { \"schemaVersion\": 1 }, \"pluginTypeId\""));

        var pluginsRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reeve-declgate-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(pluginsRoot);
        try
        {
            var act = () => CreateService(pluginsRoot).InstallAsync(actorId, externalRepoId, Request(), CancellationToken.None);

            var ex = await act.Should().ThrowAsync<PluginInstallFailedException>();
            ex.Which.Reason.Should().Be("invalid_declaration");
            ex.Which.Message.Should().Contain("declared");
            System.IO.Directory.GetFileSystemEntries(pluginsRoot, "*", System.IO.SearchOption.AllDirectories)
                .Should().BeEmpty("a refused install writes no files");
        }
        finally
        {
            System.IO.Directory.Delete(pluginsRoot, recursive: true);
        }

        (await db.PluginInstallations.CountAsync()).Should().Be(0, "a refused install must leave no installation record");
        (await db.PluginGrants.CountAsync()).Should().Be(0, "a refused install must grant nothing");
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_install_of_a_manifest_over_one_mebibyte_is_refused()
    {
        var padding = new string('p', (int)PluginManifestLimits.MaxManifestBytes + 1);
        SeedExternalRelease(ExternalRefManifestJson.Replace("\"pluginTypeId\"", $"\"padding\": \"{padding}\", \"pluginTypeId\""));

        var act = () => CreateService().InstallAsync(actorId, externalRepoId, Request(), CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("manifest_too_large");
        (await db.PluginInstallations.CountAsync()).Should().Be(0);
        (await db.PluginGrants.CountAsync()).Should().Be(0);
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }
}

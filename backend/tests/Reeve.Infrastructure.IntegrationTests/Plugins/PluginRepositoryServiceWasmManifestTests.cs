using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Versioning;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginRepositoryServiceWasmManifestTests : IDisposable
{
    private const string PluginTypeId = "wasm-plugin";
    private const string ModuleAssetName = "plugin.wasm";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";
    private const string HostVersion = "2.37.1";
    private const string FloorAboveHost = "2.39.0";
    private const string StaleBaseline = "2.69.0";
    private const string InstalledVersion = "3.8.0";
    private const string CandidateVersion = "3.9.0";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot =
        Path.Combine(Path.GetTempPath(), "reeve-wasm-manifest-" + Guid.NewGuid().ToString("N"));
    private readonly Key signingKey = Key.Create(SignatureAlgorithm.Ed25519, new KeyCreationParameters
    {
        ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
    });
    private readonly byte[] moduleBytes = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x2A];

    public PluginRepositoryServiceWasmManifestTests()
    {
        db = TestDbContextFactory.Create("wasm_manifest_" + Guid.NewGuid().ToString("N")[..16]);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));
        oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(ModuleLayer()));
    }

    public void Dispose()
    {
        signingKey.Dispose();
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Installing_a_signed_wasm_release_verifies_the_signature_its_manifest_declares()
    {
        SeedRepository(withKey: true);
        SeedRelease(CandidateVersion, signed: true, minBackendVersion: null);

        var failure = await Record.ExceptionAsync(() => CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, new Reeve.Contracts.InstallPluginFromRepositoryRequest(CandidateVersion, "Wasm"),
                CancellationToken.None));

        failure.Should().BeNull("a wasm release has no entry DLL to resolve");
        await audit.Received().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.signature.verified"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Installing_a_release_with_a_builds_list_is_refused_and_audited()
    {
        SeedRepository(withKey: false);
        SeedReleaseJson(CandidateVersion,
            $$"""{"pluginTypeId":"{{PluginTypeId}}","version":"{{CandidateVersion}}","builds":[{"runtime":"net10.0","dllAssetName":"A.dll"}]}""");

        var act = () => CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, new Reeve.Contracts.InstallPluginFromRepositoryRequest(CandidateVersion, "Wasm"),
                CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("invalid_manifest");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Installing_a_wasm_release_whose_floor_is_above_the_host_is_refused_before_the_download()
    {
        SeedRepository(withKey: false);
        SeedRelease(CandidateVersion, signed: false, minBackendVersion: FloorAboveHost);

        var act = () => CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, new Reeve.Contracts.InstallPluginFromRepositoryRequest(CandidateVersion, "Wasm"),
                CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason
            .Should().Be("incompatible_host_version");
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task Auto_update_holds_a_wasm_candidate_whose_floor_is_above_the_host_without_an_install_attempt()
    {
        SeedRepository(withKey: true);
        SeedUpdateScenario(candidateFloor: FloorAboveHost);

        await Record.ExceptionAsync(() => CreateService(CompatibilityEnforcementMode.Enforce)
            .ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action.StartsWith("plugin.install.")), Arg.Any<CancellationToken>());
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task Auto_update_acts_on_a_wasm_candidate_whose_floor_the_host_meets()
    {
        var administratorId = Guid.NewGuid();
        db.Users.Add(new User(administratorId, $"admin-{administratorId:N}", "Administrator", null, UserStatus.Active, isBuiltInAdministrator: false));
        db.UserRoles.Add(new UserRole(administratorId, Role.AdministratorId, DateTimeOffset.UnixEpoch));
        SeedRepository(withKey: true);
        SeedUpdateScenario(candidateFloor: "2.30.0");

        await Record.ExceptionAsync(() => CreateService(CompatibilityEnforcementMode.Enforce)
            .ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        await oci.ReceivedWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task The_candidate_snapshot_of_a_signed_wasm_release_predicts_a_verified_signature()
    {
        SeedRepository(withKey: true);
        SeedRelease(CandidateVersion, signed: true, minBackendVersion: null);

        var snapshot = await CreateService(CompatibilityEnforcementMode.Enforce)
            .BuildCandidateSnapshotForVersionAsync(repoId, CandidateVersion, CancellationToken.None);

        snapshot.Should().NotBeNull();
        snapshot!.SignatureStatus.Should().Be(SignatureStatus.Verified);
    }

    private byte[] ModuleLayer()
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, ModuleAssetName)
            {
                DataStream = new MemoryStream(moduleBytes),
            });
        }
        return output.ToArray();
    }

    private string ManifestJson(string version, bool signed, string? minBackendVersion)
    {
        var hex = Convert.ToHexString(SHA256.HashData(moduleBytes)).ToLowerInvariant();
        var signature = Convert.ToBase64String(SignatureAlgorithm.Ed25519.Sign(signingKey, Encoding.UTF8.GetBytes(hex)));
        return $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Wasm Plugin",
          "loader": "wasm",
          "moduleAssetName": "{{ModuleAssetName}}",
          "abiVersion": "{{Reeve.Infrastructure.Plugins.Wasm.WasmAbi.CurrentAbiVersion}}",
          "sha256": "{{LayerDigest}}"{{(signed ? $",\n  \"signature\": \"{signature}\",\n  \"signedBy\": \"reeve\"" : "")}}{{(minBackendVersion is null ? "" : $",\n  \"minBackendVersion\": \"{minBackendVersion}\"")}}
        }
        """;
    }

    private void SeedRepository(bool withKey)
    {
        var repo = new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "Wasm Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        if (withKey)
            repo.SetSigningKey(Convert.ToBase64String(signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey)), "reeve");
        db.PluginRepositories.Add(repo);
        db.SaveChanges();
    }

    private void SeedRelease(string version, bool signed, string? minBackendVersion) =>
        SeedReleaseJson(version, ManifestJson(version, signed, minBackendVersion));

    private void SeedReleaseJson(string version, string manifestJson)
    {
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, manifestJson,
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{version}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void SeedUpdateScenario(string candidateFloor)
    {
        SeedRelease(StaleBaseline, signed: false, minBackendVersion: null);
        SeedRelease(InstalledVersion, signed: false, minBackendVersion: null);
        SeedRelease(CandidateVersion, signed: true, minBackendVersion: candidateFloor);
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, [], [], [], DateTimeOffset.UnixEpoch, installedVersion: InstalledVersion));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private sealed class FakeAppVersion(SemVer version) : IAppVersionProvider
    {
        public string InformationalVersion => version.ToString();
        public SemVer Version => version;
    }

    private PluginRepositoryService CreateService(CompatibilityEnforcementMode mode)
    {
        SemVer.TryParse(HostVersion, out var host);
        var enforcer = new CompatibilityEnforcer(
            new FakeAppVersion(host), Options.Create(new CompatibilityOptions { CompatibilityEnforcement = mode }));
        var pluginsOptions = Options.Create(new PluginsOptions { PluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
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
            oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                pluginsOptions,
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            enforcer,
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
            rollFleet: Substitute.For<IPluginRollFleetGate>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            hostRuntime: HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSigningKeyRevalidationTests : IDisposable
{
    private const string PluginTypeId = "matter";
    private const string DllAssetName = "ReevePluginMatter.dll";
    private const string Version = "2.15.0";

    private const string RolledBackFromVersion = "2.16.0";

    private const string Framework = "net11.0";

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly string pluginsRoot;
    private readonly Guid repoId = Guid.NewGuid();
    private Guid installationId;
    private readonly Guid actorId = Guid.NewGuid();
    private readonly MlDsaTestKey signingKey = new();
    private readonly string publicKeyBase64;
    private readonly string wrongPublicKeyBase64;
    private readonly string releaseManifest;
    private string dllSha256 = string.Empty;

    public PluginSigningKeyRevalidationTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), $"reeve-revalidate-{Guid.NewGuid():N}");

        publicKeyBase64 = signingKey.PublicKeyBase64;

        using var other = new MlDsaTestKey();
        wrongPublicKeyBase64 = other.PublicKeyBase64;

        releaseManifest = LayOutInstalledPluginAndSign();
    }

    public void Dispose()
    {
        signingKey.Dispose();
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    private string BuildDirectoryOf(string version) => Path.Combine(pluginsRoot, repoId.ToString("D"), version, Framework);

    private string SignedManifest(string version, string sha, MlDsaTestKey key)
    {
        var unsigned = $$"""
            {
              "pluginTypeId": "{{PluginTypeId}}", "version": "{{version}}", "displayName": "Matter",
              "dllAssetName": "{{DllAssetName}}",
              "builds": [{ "targetFramework": "{{Framework}}", "sha256": "{{sha}}", "minSdkVersion": "1.0.0" }],
              "signedBy": "reeve", "capabilities": []
            }
            """;
        var root = JsonNode.Parse(unsigned)!.AsObject();
        root["builds"]![0]!["signature"] = key.SignBuild(unsigned, Framework, BuildDirectoryOf(version), DllAssetName);
        return root.ToJsonString();
    }

    private string LayOutInstalledPluginAndSign()
    {
        var buildDir = BuildDirectoryOf(Version);
        Directory.CreateDirectory(buildDir);
        var dllBytes = Encoding.UTF8.GetBytes("not a real assembly — the verifier only hashes bytes");
        File.WriteAllBytes(Path.Combine(buildDir, DllAssetName), dllBytes);

        dllSha256 = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        return SignedManifest(Version, dllSha256, signingKey);
    }

    private void LayOutRolledBackFromVersionSignedBy(MlDsaTestKey key)
    {
        var buildDir = BuildDirectoryOf(RolledBackFromVersion);
        Directory.CreateDirectory(buildDir);
        var dllBytes = Encoding.UTF8.GetBytes("a different build — therefore a different hash and a different signature");
        File.WriteAllBytes(Path.Combine(buildDir, DllAssetName), dllBytes);

        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, RolledBackFromVersion,
            DateTimeOffset.UnixEpoch,
            SignedManifest(RolledBackFromVersion, sha, key),
            $"registry.example/reeve-plugin-matter:{RolledBackFromVersion}", new string('b', 64), false,
            DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void TamperTheInstalledArtifact() =>
        File.WriteAllBytes(
            Path.Combine(BuildDirectoryOf(Version), DllAssetName),
            Encoding.UTF8.GetBytes("swapped in after install"));

    private void Seed(string? repoKey, SignatureStatus recordedStatus)
    {
        var repo = new PluginRepository(repoId, "registry.example/reeve-plugin-matter", "Matter", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        if (repoKey != null) repo.SetSigningKey(repoKey, "reeve");
        db.PluginRepositories.Add(repo);

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, Version,
            DateTimeOffset.UnixEpoch,
            releaseManifest,
            "registry.example/reeve-plugin-matter:2.15.0", new string('a', 64), false, DateTimeOffset.UnixEpoch));

        var installation = new PluginInstallation(repoId, PluginTypeId, Version, actorId, DateTimeOffset.UnixEpoch);
        installation.SetSignature(
            recordedStatus, recordedStatus == SignatureStatus.Verified ? repoKey : null);
        db.PluginInstallations.Add(installation);
        db.SaveChanges();
        installationId = installation.Id;
    }

    private PluginRepositoryService CreateService()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), authz, Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions, new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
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
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private async Task<SignatureStatus> StatusAfterAsync(string? newKey)
    {
        await CreateService().SetSigningKeyAsync(actorId, repoId,
            new SetPluginRepositorySigningKeyRequest(newKey, newKey is null ? null : "reeve"), cancellationToken: default);
        return (await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId)).SignatureStatus;
    }

    [Fact]
    public async Task Pinning_the_right_key_repairs_a_plugin_installed_without_one()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.Verified,
            "the release was always correctly signed — only the key was missing, and waiting for the " +
            "next pod restart is what made the UI contradict the operator");
    }

    [Fact]
    public async Task A_pre_split_release_is_not_revalidated_so_a_key_change_does_not_rewrite_its_verdict()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        db.PluginRepositoryReleases.RemoveRange(await db.PluginRepositoryReleases.ToListAsync());
        var preSplit = JsonNode.Parse(releaseManifest)!.AsObject();
        preSplit["builds"]![0]!["signature"] = Convert.ToBase64String(new byte[64]);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, Version,
            DateTimeOffset.UnixEpoch, preSplit.ToJsonString(),
            "registry.example/reeve-plugin-matter:2.15.0", new string('a', 64), false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.Unsigned, "a revalidation that ran would have judged the Ed25519 signature and recorded a failure");
    }

    [Fact]
    public async Task Pinning_records_the_key_that_did_the_verifying()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);

        await StatusAfterAsync(publicKeyBase64);

        var installation = await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        installation.VerifyingPublicKeyMlDsa65.Should().Be(publicKeyBase64,
            "the anomaly detector compares this against the next candidate to spot a rotation");
    }

    [Fact]
    public async Task Pinning_the_wrong_key_reports_failure_rather_than_inventing_success()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);

        var status = await StatusAfterAsync(wrongPublicKeyBase64);

        status.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public async Task Clearing_the_key_walks_the_record_back_to_Unsigned()
    {
        Seed(repoKey: publicKeyBase64, recordedStatus: SignatureStatus.Verified);

        var status = await StatusAfterAsync(null);

        status.Should().Be(SignatureStatus.Unsigned,
            "leaving it Verified with a stale key makes the NEXT update compare Verified -> Unsigned " +
            "and raise a false critical signature_dropped");
    }

    [Fact]
    public async Task Clearing_the_key_forgets_the_key_that_verified()
    {
        Seed(repoKey: publicKeyBase64, recordedStatus: SignatureStatus.Verified);

        await StatusAfterAsync(null);

        var installation = await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        installation.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public async Task A_replica_holding_no_artifacts_changes_nothing_and_does_not_throw()
    {
        Directory.Delete(pluginsRoot, recursive: true);
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public async Task The_sweep_grades_the_pinned_version_not_the_highest_left_on_disk()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        using var stranger = new MlDsaTestKey();
        LayOutRolledBackFromVersionSignedBy(stranger);

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.Verified,
            "the record is pinned at 2.15.0 and that artifact IS correctly signed by this key; " +
            "2.16.0 sits on disk from a rollback and is not the version this host loads");
    }

    [Fact]
    public async Task A_tampered_installed_artifact_is_not_excused_by_a_genuine_newer_one_on_disk()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        LayOutRolledBackFromVersionSignedBy(signingKey);
        TamperTheInstalledArtifact();

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.VerificationFailed,
            "the version this host loads was tampered with; a green badge here is a tamper check reporting " +
            "success about a file it never looked at");
    }

    [Fact]
    public async Task A_tampered_installed_artifact_records_no_verifying_key()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        LayOutRolledBackFromVersionSignedBy(signingKey);
        TamperTheInstalledArtifact();

        await StatusAfterAsync(publicKeyBase64);

        var installation = await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        installation.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public async Task A_version_this_replica_does_not_hold_is_left_alone_even_when_another_is_present()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        LayOutRolledBackFromVersionSignedBy(signingKey);
        Directory.Delete(Path.Combine(pluginsRoot, repoId.ToString("D"), Version), recursive: true);

        var status = await StatusAfterAsync(publicKeyBase64);

        status.Should().Be(SignatureStatus.Unsigned,
            "only 2.16.0 is on disk and the record pins 2.15.0, so there is nothing here to grade");
    }

    [Fact]
    public async Task Revalidation_leaves_an_unrelated_repositorys_installations_alone()
    {
        Seed(repoKey: null, recordedStatus: SignatureStatus.Unsigned);
        var otherInstallation = new PluginInstallation(
            Guid.NewGuid(), "spotify", "1.0.0", actorId, DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(otherInstallation);
        await db.SaveChangesAsync();

        await StatusAfterAsync(publicKeyBase64);

        var reloaded = await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.Id == otherInstallation.Id);
        reloaded.SignatureStatus.Should().Be(SignatureStatus.Unknown,
            "a key pinned on one repository says nothing about another's plugins");
    }
}

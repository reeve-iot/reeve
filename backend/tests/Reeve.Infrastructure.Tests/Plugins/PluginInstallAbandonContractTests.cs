using System.Formats.Tar;
using System.Security.Cryptography;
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
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallAbandonContractTests : IAsyncDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "1.1.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string OciHost = "registry.example";

    private static readonly byte[] LayerBlob = BuildTarWithRealAssembly();
    private static readonly string LayerBlobDigest = Convert.ToHexString(SHA256.HashData(LayerBlob)).ToLowerInvariant();
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly MutexRig rig = new();
    private readonly List<ReeveDbContext> contexts = [];
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-abandon-" + Guid.NewGuid().ToString("N"));
    private readonly Reeve.Plugins.Testing.TestPluginArtifactStore store = new();
    private readonly INativePluginTypeRegistrar registrar = Substitute.For<INativePluginTypeRegistrar>();
    private int pulls;

    public PluginInstallAbandonContractTests()
    {
        Directory.CreateDirectory(pluginsRoot);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref pulls);
                return Task.FromResult(LayerBlob);
            });

        using var seed = NewDb();
        TestPoolRows.AddDefault(seed);
        SystemAdministratorSeed.Add(seed);
        seed.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        foreach (var version in new[] { OldVersion, NewVersion })
        {
            seed.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestJson(version),
                $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{version}", LayerBlobDigest, false, DateTimeOffset.UnixEpoch));
        }

        seed.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Zigbee2MQTT", isEnabled: false, DateTimeOffset.UnixEpoch));
        seed.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: null));
        seed.SaveChanges();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in contexts)
        {
            await context.DisposeAsync();
        }

        await rig.DisposeAsync();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task An_install_whose_lock_is_lost_after_its_record_committed_still_completes_its_tail()
    {
        var recorder = new RecordingMutexProvider(rig.Provider);
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.permissions.granted"), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(recorder.Last!);
            });

        var response = await Service(recorder, NewDb(), audit).InstallAsync(actorId, repoId, Request(OldVersion));

        response.PluginTypeId.Should().Be(PluginTypeId, "the committed install is reported as the success it is");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.succeeded"), Arg.Any<CancellationToken>());
        (await InstalledVersionAsync()).Should().Be(OldVersion);
    }

    [Fact]
    public async Task An_install_whose_request_is_cancelled_after_its_record_committed_still_completes_its_tail()
    {
        using var request = new CancellationTokenSource();
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.permissions.granted"), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                request.Cancel();
                return Task.CompletedTask;
            });

        var response = await Service(rig.Provider, NewDb(), audit).InstallAsync(actorId, repoId, Request(OldVersion), cancellationToken: request.Token);

        response.PluginTypeId.Should().Be(PluginTypeId, "a client that went away after the commit does not undo the install");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.succeeded"),
            Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
        await registrar.Received(1).RegisterFromDirectoryAsync(
            Arg.Any<string>(), OldVersion, Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
    }

    [Fact]
    public async Task An_auto_update_abandoned_before_its_record_commits_leaves_the_grant_at_the_installed_version()
    {
        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(OldVersion));
        await using (var seed = NewDb())
        {
            seed.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                Guid.NewGuid(), PluginTypeId, repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, Now));
            await seed.SaveChangesAsync();
        }

        var recorder = new RecordingMutexProvider(rig.Provider);
        var pullsBefore = pulls;
        var db = new HookedDbContext(Options(), () => pulls > pullsBefore, async () =>
        {
            rig.Phase.Set(ReplicaPhase.Draining);
            await MutexRig.LostAsync(recorder.Last!);
        });
        contexts.Add(db);
        var audit = Substitute.For<IAuditWriter>();

        await Service(recorder, db, audit).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        (await InstalledVersionAsync()).Should().Be(OldVersion, "the loop's final save must not commit the abandoned install's grant");
        (await ReadDb(d => d.PluginInstallations.AsNoTracking().SingleAsync(i => i.PluginTypeId == PluginTypeId)))
            .InstalledVersion.Should().Be(OldVersion);
        File.Exists(Path.Combine(pluginsRoot, repoId.ToString("D"), NewVersion, InstalledPluginManifest.FileName))
            .Should().BeFalse("an install abandoned at the commit boundary promoted nothing out of staging");
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.autoupdate.applied"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_auto_update_abandoned_mid_install_leaves_the_later_subscriptions_for_the_next_pass()
    {
        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(OldVersion));
        var laterSubscription = Guid.NewGuid();
        await using (var seed = NewDb())
        {
            seed.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                Guid.NewGuid(), PluginTypeId, repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, Now));
            await seed.SaveChangesAsync();
            seed.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                laterSubscription, "other-plugin", repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, Now));
            await seed.SaveChangesAsync();
        }

        var recorder = new RecordingMutexProvider(rig.Provider);
        var pullsBefore = pulls;
        var db = new HookedDbContext(Options(), () => pulls > pullsBefore, async () =>
        {
            rig.Phase.Set(ReplicaPhase.Draining);
            await MutexRig.LostAsync(recorder.Last!);
        });
        contexts.Add(db);

        await Service(recorder, db, Substitute.For<IAuditWriter>()).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        (await InstalledVersionAsync()).Should().Be(OldVersion);
        (await ReadDb(d => d.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(s => s.Id == laterSubscription)))
            .LastCheckedUtc.Should().BeNull("an abandoned install stops the pass; the next pass looks at the rest");
    }

    [Fact]
    public async Task An_install_whose_lock_is_lost_before_its_record_commits_stores_no_artifact_and_commits_no_grant()
    {
        var recorder = new RecordingMutexProvider(rig.Provider);
        var db = new HookedDbContext(Options(), () => pulls > 0, async () =>
        {
            rig.Phase.Set(ReplicaPhase.Draining);
            await MutexRig.LostAsync(recorder.Last!);
        });
        contexts.Add(db);

        var act = () => Service(recorder, db, Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(NewVersion));

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        (await store.GetAsync(LayerBlobDigest)).Should().BeNull("the stop comes before the cluster's copy is placed, so the retry places it");
        (await InstalledVersionAsync()).Should().BeNull();
    }

    [Fact]
    public async Task An_auto_update_that_fails_after_its_grant_is_tracked_does_not_let_its_failure_audit_commit_the_grant()
    {
        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(OldVersion));
        await using (var seed = NewDb())
        {
            seed.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                Guid.NewGuid(), PluginTypeId, repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, Now));
            await seed.SaveChangesAsync();
        }

        var db = new FailingOnceDbContext(Options(), NewVersion);
        contexts.Add(db);
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(async _ => { await db.SaveChangesAsync(); });

        await Service(rig.Provider, db, audit).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        db.Failed.Should().BeTrue("the record commit failed with the new grant tracked");
        (await InstalledVersionAsync()).Should().Be(OldVersion, "every audit write saves the context, so the failed step must have dropped its grant");
        await audit.Received().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.autoupdate.applied"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_auto_update_whose_install_reports_an_anomaly_the_prediction_missed_parks_the_subscription_once()
    {
        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(OldVersion));
        using var signingKey = new MlDsaTestKey();
        var trustedKey = signingKey.PublicKeyBase64;
        await using (var seed = NewDb())
        {
            (await seed.PluginRepositories.SingleAsync(r => r.Id == repoId)).SetSigningKey(trustedKey, null);
            (await seed.PluginInstallations.SingleAsync(i => i.PluginTypeId == PluginTypeId)).SetSignature(SignatureStatus.Verified, trustedKey);
            seed.PluginRepositoryReleases.Remove(await seed.PluginRepositoryReleases.SingleAsync(r => r.Version == NewVersion));
            seed.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch,
                ManifestJson(NewVersion).Replace("\"sha256\"", $"\"signature\": \"{Convert.ToBase64String(new byte[3309])}\", \"sha256\""),
                $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerBlobDigest, false, DateTimeOffset.UnixEpoch));
            seed.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                Guid.NewGuid(), PluginTypeId, repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, Now));
            await seed.SaveChangesAsync();
        }

        var audit = Substitute.For<IAuditWriter>();
        await Service(rig.Provider, NewDb(), audit).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        var pullsAfterPark = pulls;
        await Service(rig.Provider, NewDb(), audit).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        var sub = await ReadDb(d => d.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync());
        sub.PendingApprovalVersion.Should().Be(NewVersion, "a signature that does not verify is a takeover signal the operator must approve");
        sub.PendingApprovalAnomaliesJson.Should().Contain(PluginAnomalyCodes.SignatureDropped);
        pulls.Should().Be(pullsAfterPark, "a parked candidate is not downloaded again until the operator decides");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.autoupdate.applied"), Arg.Any<CancellationToken>());
        (await InstalledVersionAsync()).Should().Be(OldVersion);
    }

    [Fact]
    public async Task Installing_an_installed_type_from_another_repository_requires_acknowledging_the_source_change()
    {
        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, repoId, Request(OldVersion));
        var otherRepoId = Guid.NewGuid();
        await using (var seed = NewDb())
        {
            seed.PluginRepositories.Add(new PluginRepository(
                otherRepoId, $"{OciHost}/someone-else/{PluginTypeId}", "Fork", null, true,
                PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            seed.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), otherRepoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson(NewVersion),
                $"{OciHost}/someone-else/{PluginTypeId}:{NewVersion}", LayerBlobDigest, false, DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        var act = () => Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, otherRepoId, Request(NewVersion));

        var anomaly = (await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>()).Which.Anomalies
            .Should().ContainSingle(a => a.Code == PluginAnomalyCodes.SourceRepositoryChanged).Which;
        anomaly.Severity.Should().Be(PluginAnomalySeverity.Critical);
        anomaly.Previous.Should().Be($"{OciHost}/reeve-common-plugins/{PluginTypeId}");
        (await ReadDb(d => d.PluginInstallations.AsNoTracking().SingleAsync())).RepositoryId.Should().Be(repoId);

        await Service(rig.Provider, NewDb(), Substitute.For<IAuditWriter>()).InstallAsync(actorId, otherRepoId,
            Request(NewVersion) with { AcknowledgedAnomalies = ["unsigned_install", PluginAnomalyCodes.SourceRepositoryChanged] });

        (await ReadDb(d => d.PluginInstallations.AsNoTracking().SingleAsync(i => i.RepositoryId == otherRepoId)))
            .InstalledVersion.Should().Be(NewVersion, "an acknowledged source switch installs as before");
    }

    private async Task<string?> InstalledVersionAsync() =>
        (await ReadDb(d => d.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repoId))).InstalledVersion;

    private InstallPluginFromRepositoryRequest Request(string version) =>
        new(version, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    private DbContextOptions<ReeveDbContext> Options() =>
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options;

    private ReeveDbContext NewDb()
    {
        var db = new ReeveDbContext(Options());
        contexts.Add(db);
        return db;
    }

    private async Task<T> ReadDb<T>(Func<ReeveDbContext, Task<T>> read)
    {
        await using var db = new ReeveDbContext(Options());
        return await read(db);
    }

    private PluginRepositoryService Service(IClusterMutexProvider mutexes, ReeveDbContext db, IAuditWriter audit)
    {
        var pluginsOptions = Microsoft.Extensions.Options.Options.Create(
            new PluginsOptions { CustomPluginsDirectory = pluginsRoot, InstallLockWaitSeconds = 0 });
        var hostPolicy = new RepositoryHostPolicy(Microsoft.Extensions.Options.Options.Create(
            new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        registrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null));

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IInstanceConfigReader>(),
            Substitute.For<IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            mutexes,
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            registrar,
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            store,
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
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private static string ManifestJson(string version) => $$"""
        { "pluginTypeId": "{{PluginTypeId}}", "version": "{{version}}", "displayName": "Zigbee2MQTT", "dllAssetName": "{{DllAssetName}}", "declared": {{PluginFixtureEntry.DeclaredSection}},
          "minSdkVersion": "1.0.0",
          "sha256": "{{PluginFixtureEntry.Sha256}}" }
        """;

    private static string RealAssemblyPath()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
    }

    private static byte[] BuildTarWithRealAssembly()
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(RealAssemblyPath());
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }

        return output.ToArray();
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class FailingOnceDbContext(DbContextOptions<ReeveDbContext> options, string version) : ReeveDbContext(options)
    {
        public bool Failed { get; private set; }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            if (!Failed && ChangeTracker.Entries<PluginGrant>().Any(e => e.State == EntityState.Modified && e.Entity.InstalledVersion == version))
            {
                Failed = true;
                throw new InvalidOperationException("the record could not be committed");
            }

            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    private sealed class HookedDbContext(
        DbContextOptions<ReeveDbContext> options, Func<bool> armed, Func<Task> afterFirstArmedSave)
        : ReeveDbContext(options)
    {
        private Func<Task>? hook = afterFirstArmedSave;

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (hook is { } pending && armed())
            {
                hook = null;
                await pending();
            }

            return saved;
        }
    }
}

using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Authorization;
using Reeve.Application.Bootstrap;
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
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceOperationLockTests : IAsyncDisposable
{
    private const string OciHost = "registry.example";
    private const string Slug = $"{OciHost}/reeve/reeve-plugin-matter";
    private const string Version = "2.11.8";
    private const string Layer = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static readonly DateTimeOffset PreviousSync = new(2026, 7, 21, 17, 45, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 7, 21, 19, 7, 4, TimeSpan.Zero);

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly MutexRig rig = new();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly List<ReeveDbContext> contexts = [];

    public PluginRepositoryServiceOperationLockTests()
    {
        using var seed = NewDb();
        var repo = new PluginRepository(
            repoId, Slug, "Matter", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        repo.MarkSyncSuccess(PreviousSync);
        seed.PluginRepositories.Add(repo);
        seed.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, Version, DateTimeOffset.UnixEpoch, ManifestJson(), $"{Slug}@{Layer}", Layer.Replace("sha256:", ""), false, Now));
        seed.SaveChanges();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in contexts)
        {
            await context.DisposeAsync();
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task A_held_sync_lock_makes_a_second_trigger_skip()
    {
        var peer = new PeerReplica(rig);
        await using var held = await peer.Provider.TryAcquireAsync($"plugin-repo-sync:{repoId}");
        held.Should().NotBeNull();

        await Service(rig.Provider).SyncWithLockAsync(repoId, null, CancellationToken.None);

        await ociClient.DidNotReceiveWithAnyArgs().ListTagsAsync(default!, default, default);
        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(PreviousSync, "the pass did not run");
    }

    [Fact]
    public async Task An_operator_sync_waits_for_the_holder_then_runs_its_own_pass()
    {
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        var peer = new PeerReplica(rig);
        var held = await peer.Provider.TryAcquireAsync($"plugin-repo-sync:{repoId}");
        held.Should().NotBeNull();
        var pacing = new TimerSignallingTimeProvider();

        var sync = Service(rig.Provider, timeProvider: pacing).SyncRepositoryAsync(actorId, repoId);
        await pacing.TimerCreated.WaitAsync(MutexRig.Bound);

        sync.IsCompleted.Should().BeFalse("the holder's pass is still running, so no pass of the operator's own has run");
        await ociClient.DidNotReceiveWithAnyArgs().ListTagsAsync(default!, default, default);

        await held!.DisposeAsync();
        pacing.Advance(TimeSpan.FromSeconds(1));
        await sync.WaitAsync(MutexRig.Bound);

        await ociClient.Received(1).ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(Now, "the operator's own pass ran and recorded itself");
        rig.Slots.ValidRows($"plugin-repo-sync:{repoId}").Should().Be(0);
    }

    [Fact]
    public async Task An_operator_sync_cancelled_while_it_waits_fails_and_runs_no_pass()
    {
        var peer = new PeerReplica(rig);
        await using var held = await peer.Provider.TryAcquireAsync($"plugin-repo-sync:{repoId}");
        held.Should().NotBeNull();
        var pacing = new TimerSignallingTimeProvider();
        using var cts = new CancellationTokenSource();

        var sync = Service(rig.Provider, timeProvider: pacing).SyncRepositoryAsync(actorId, repoId, cts.Token);
        await pacing.TimerCreated.WaitAsync(MutexRig.Bound);
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => sync.WaitAsync(MutexRig.Bound)).Should().ThrowAsync<OperationCanceledException>();
        await ociClient.DidNotReceiveWithAnyArgs().ListTagsAsync(default!, default, default);
        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(PreviousSync, "a sync that never ran is not reported as one");
    }

    [Fact]
    public async Task An_operator_sync_on_a_replica_that_is_not_serving_is_refused_at_once()
    {
        rig.Phase.Set(ReplicaPhase.Draining);
        var pacing = new TimerSignallingTimeProvider();

        var sync = Service(rig.Provider, timeProvider: pacing, replicaPhase: rig.Phase).SyncRepositoryAsync(actorId, repoId);

        (await FluentActions.Awaiting(() => sync.WaitAsync(MutexRig.Bound)).Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.ReplicaNotServingReason);
        pacing.TimerCreated.IsCompleted.Should().BeFalse("a replica that takes no locks has nothing to wait for");
        await ociClient.DidNotReceiveWithAnyArgs().ListTagsAsync(default!, default, default);
    }

    [Fact]
    public async Task An_operator_sync_whose_lock_is_lost_mid_pass_is_refused_not_reported_as_done()
    {
        var recorder = new RecordingMutexProvider(rig.Provider);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Version });
        ociClient.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(recorder.Last!);
                return Descriptor();
            });

        var sync = Service(recorder, replicaPhase: rig.Phase).SyncRepositoryAsync(actorId, repoId);

        (await FluentActions.Awaiting(() => sync.WaitAsync(MutexRig.Bound)).Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(PreviousSync, "the pass saved nothing");
    }

    [Fact]
    public async Task A_system_sync_skips_a_held_lock_without_waiting()
    {
        var peer = new PeerReplica(rig);
        await using var held = await peer.Provider.TryAcquireAsync($"plugin-repo-sync:{repoId}");
        held.Should().NotBeNull();
        var pacing = new TimerSignallingTimeProvider();

        await Service(rig.Provider, timeProvider: pacing).SyncRepositorySystemAsync(repoId).WaitAsync(MutexRig.Bound);

        pacing.TimerCreated.IsCompleted.Should().BeFalse("a background trigger never waits for the holder");
        await ociClient.DidNotReceiveWithAnyArgs().ListTagsAsync(default!, default, default);
    }

    [Fact]
    public async Task A_free_sync_lock_runs_the_pass_and_frees_the_key_after_it()
    {
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());

        await Service(rig.Provider).SyncWithLockAsync(repoId, null, CancellationToken.None);

        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(Now);
        rig.Slots.ValidRows($"plugin-repo-sync:{repoId}").Should().Be(0);
    }

    [Fact]
    public async Task A_drain_during_the_walk_abandons_the_sync_before_it_saves()
    {
        var recorder = new RecordingMutexProvider(rig.Provider);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Version });
        ociClient.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(recorder.Last!);
                return Descriptor();
            });

        await Service(recorder).SyncWithLockAsync(repoId, null, CancellationToken.None);

        var repo = await ReadRepoAsync();
        repo.LastSyncedAtUtc.Should().Be(PreviousSync, "nothing is saved by a walk that lost its lock");
        repo.LastSyncError.Should().BeNull("an abandoned pass is not a failure");
        (await ReadDb(db => db.PluginRepositoryReleases.CountAsync())).Should().Be(1, "only the seeded release; the walk's own were not saved");
        rig.Slots.ValidRows($"plugin-repo-sync:{repoId}").Should().Be(0, "the lock is released when the pass ends");
    }

    [Fact]
    public async Task An_abandoned_walk_is_not_committed_by_the_next_repository_synced_on_the_same_context()
    {
        const string newTag = "2.12.0";
        var otherRepoId = Guid.NewGuid();
        await using (var seed = NewDb())
        {
            seed.PluginRepositories.Add(new PluginRepository(
                otherRepoId, $"{OciHost}/reeve/other", "Other", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        var recorder = new RecordingMutexProvider(rig.Provider);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { newTag });
        ociClient.ListTagsAsync($"{OciHost}/reeve/other", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        ociClient.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(recorder.Last!);
                return Descriptor(newTag);
            });
        var service = Service(recorder);

        await service.SyncWithLockAsync(repoId, null, CancellationToken.None);
        rig.Phase.Set(ReplicaPhase.Serving);
        await service.SyncWithLockAsync(otherRepoId, null, CancellationToken.None);

        (await ReadDb(db => db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repoId)))
            .Should().Be(1, "the abandoned walk's release was dropped, not committed under the other repository's save");
        (await ReadDb(db => db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == otherRepoId)))
            .LastSyncedAtUtc.Should().Be(Now, "the other repository's own walk completed");
    }

    [Fact]
    public async Task A_walk_that_fails_after_its_lock_was_lost_is_neither_recorded_nor_committed_by_the_next_repository()
    {
        var otherRepoId = Guid.NewGuid();
        await using (var seed = NewDb())
        {
            seed.PluginRepositories.Add(new PluginRepository(
                otherRepoId, $"{OciHost}/reeve/other", "Other", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        var recorder = new RecordingMutexProvider(rig.Provider);
        var audit = Substitute.For<IAuditWriter>();
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "2.12.0", "2.13.0" });
        ociClient.ListTagsAsync($"{OciHost}/reeve/other", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        ociClient.GetPluginDescriptorAsync($"{Slug}:2.13.0", Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Descriptor("2.13.0"));
        ociClient.GetPluginDescriptorAsync($"{Slug}:2.12.0", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => LoseLockThenFailAsync(recorder));
        var service = Service(recorder, audit);

        var act = () => service.SyncWithLockAsync(repoId, null, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
        rig.Phase.Set(ReplicaPhase.Serving);
        await service.SyncWithLockAsync(otherRepoId, null, CancellationToken.None);

        (await ReadDb(db => db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repoId)))
            .Should().Be(1, "the failed walk's release was dropped, not committed under the other repository's save");
        (await ReadRepoAsync()).LastSyncError.Should().BeNull("a peer may hold the key now, so a walk that lost it writes no error");
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.repository.sync_failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_sync_loop_walks_each_repository_on_a_context_of_its_own()
    {
        await using (var seed = NewDb())
        {
            seed.PluginRepositories.Add(new PluginRepository(
                Guid.NewGuid(), $"{OciHost}/reeve/other", "Other", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        ociClient.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        var created = new List<ReeveDbContext>();
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var db = NewDb();
            created.Add(db);
            return db;
        });
        services.AddScoped(sp => Service(rig.Provider, null, sp.GetRequiredService<ReeveDbContext>()));
        await using var provider = services.BuildServiceProvider();
        var job = new PluginRepositorySyncJob(
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new PluginsOptions()),
            TimeProvider.System, NullLogger<PluginRepositorySyncJob>.Instance);

        await job.SyncAllRepositoriesAsync(new Reeve.Tests.Shared.TestOwnedContext(PluginRepositorySyncJob.Key), CancellationToken.None);

        created.Should().HaveCount(3, "one context to list the repositories and one for each walk, so no walk saves another's work");
        (await ReadRepoAsync()).LastSyncedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task The_auto_update_walk_stops_when_the_sync_lock_is_already_lost()
    {
        await using (var db = NewDb())
        {
            db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
                Guid.NewGuid(), "matter", repoId, "2.0.0", PluginAutoUpdateMode.FollowLatestPatch, Now));
            await db.SaveChangesAsync();
        }

        await Service(rig.Provider).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None, new CancellationToken(true));

        (await ReadDb(db => db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync()))
            .LastCheckedUtc.Should().BeNull("the subscription was not looked at; the next pass will");
    }

    [Fact]
    public async Task Two_installs_of_one_plugin_on_two_hosts_run_once()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditA = Substitute.For<IAuditWriter>();
        auditA.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await proceed.Task;
        });
        var auditB = Substitute.For<IAuditWriter>();
        var hostB = new PeerReplica(rig);

        var first = Service(rig.Provider, auditA).InstallAsync(actorId, repoId, Request());
        await entered.Task.WaitAsync(MutexRig.Bound);

        var second = () => Service(hostB.Provider, auditB).InstallAsync(actorId, repoId, Request());
        (await second.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason, "the second host is refused, not queued behind a finished install");

        proceed.SetResult();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<PluginInstallFailedException>();

        await auditA.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.started"), Arg.Any<CancellationToken>());
        await auditB.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.started"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_install_whose_lock_is_lost_stops_before_it_downloads_and_audits_no_failure()
    {
        var recorder = new RecordingMutexProvider(rig.Provider);
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (recorder.Last is { } mutex && !mutex.Lost.IsCancellationRequested)
            {
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(mutex);
            }
        });

        var act = () => Service(recorder, audit).InstallAsync(actorId, repoId, Request());

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        await ociClient.DidNotReceiveWithAnyArgs().PullArtifactAsync(default!, default, default);
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    private async Task<OciPluginDescriptor> LoseLockThenFailAsync(RecordingMutexProvider recorder)
    {
        rig.Phase.Set(ReplicaPhase.Draining);
        await MutexRig.LostAsync(recorder.Last!);
        throw new InvalidOperationException("the registry dropped the connection");
    }

    private static InstallPluginFromRepositoryRequest Request() =>
        new(Version, "Matter", IsEnabled: false, GrantedPermissions: []);

    private static string ManifestJson(string version = Version) => $$"""
        { "pluginTypeId": "matter", "version": "{{version}}", "displayName": "Matter", "dllAssetName": "Matter.dll",
          "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1" }
        """;

    private static OciPluginDescriptor Descriptor(string version = Version) =>
        new(Encoding.UTF8.GetBytes(ManifestJson(version)), "application/json",
            "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            "application/vnd.reeve.plugin.layer.v1.tar", Layer);

    private ReeveDbContext NewDb()
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);
        contexts.Add(db);
        return db;
    }

    private async Task<PluginRepository> ReadRepoAsync() =>
        await ReadDb(db => db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId));

    private async Task<T> ReadDb<T>(Func<ReeveDbContext, Task<T>> read)
    {
        await using var db = NewDb();
        return await read(db);
    }

    private PluginRepositoryService Service(
        IClusterMutexProvider mutexes, IAuditWriter? audit = null, ReeveDbContext? scopeDb = null, TimeProvider? timeProvider = null,
        IReplicaPhase? replicaPhase = null)
    {
        var db = scopeDb ?? NewDb();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var pluginsOptions = Options.Create(new PluginsOptions { InstallLockWaitSeconds = 0 });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit ?? Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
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
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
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
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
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
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            timeProvider: timeProvider,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: replicaPhase ?? rig.Phase,
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }
}

internal sealed class TimerSignallingTimeProvider : FakeTimeProvider
{
    private readonly TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task TimerCreated => created.Task;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        created.TrySetResult();
        return timer;
    }
}

internal sealed class RecordingMutexProvider(IClusterMutexProvider inner) : IClusterMutexProvider
{
    public IClusterMutex? Last { get; private set; }

    public async Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        var mutex = await inner.TryAcquireAsync(key, cancellationToken);
        Last = mutex ?? Last;
        return mutex;
    }
}

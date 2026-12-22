using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        TestPoolRows.AddDefault(seed);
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
    public async Task The_sync_loop_syncs_every_enabled_repository()
    {
        await using (var seed = NewDb())
        {
            seed.PluginRepositories.Add(new PluginRepository(
                Guid.NewGuid(), $"{OciHost}/reeve/other", "Other", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        ociClient.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        var services = new ServiceCollection();
        services.AddScoped(_ => NewDb());
        services.AddScoped(_ => Service(rig.Provider));
        await using var provider = services.BuildServiceProvider();
        var job = new PluginRepositorySyncJob(
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new PluginsOptions()),
            TimeProvider.System, NullLogger<PluginRepositorySyncJob>.Instance);

        await job.SyncAllRepositoriesAsync(new Reeve.Tests.Shared.TestOwnedContext(PluginRepositorySyncJob.Key), CancellationToken.None);

        (await ReadDb(db => db.PluginRepositories.AsNoTracking().Select(r => r.LastSyncedAtUtc).ToListAsync()))
            .Should().Equal(Now, Now);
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

    private static InstallPluginFromRepositoryRequest Request() =>
        new(Version, "Matter", IsEnabled: false, GrantedPermissions: []);

    private static string ManifestJson() => $$"""
        { "pluginTypeId": "matter", "version": "{{Version}}", "displayName": "Matter", "dllAssetName": "Matter.dll", "declared": {{PluginFixtureEntry.DeclaredSection}},
          "minSdkVersion": "1.0.0",
          "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1" }
        """;

    private ReeveDbContext NewDb()
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);
        contexts.Add(db);
        return db;
    }

    private async Task<T> ReadDb<T>(Func<ReeveDbContext, Task<T>> read)
    {
        await using var db = NewDb();
        return await read(db);
    }

    private PluginRepositoryService Service(IClusterMutexProvider mutexes, IAuditWriter? audit = null)
    {
        var db = NewDb();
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
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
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
            repositorySyncs: new DirectRepositorySyncs(() => Service(mutexes, audit)),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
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

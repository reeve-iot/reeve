using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstallIdentityLockTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string PluginTypeId = "reeve.example.racer";

    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string root = Path.Combine(Path.GetTempPath(), "reeve-identity-lock-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, byte[]> layers = [];
    private readonly List<IDisposable> disposables = [];

    public PluginInstallIdentityLockTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    public void Dispose()
    {
        foreach (var disposable in disposables)
            disposable.Dispose();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Two_replicas_installing_different_versions_of_one_type_leave_one_grant_at_the_version_that_finished_last()
    {
        const string DbName = "plugin_install_identity_lock";
        var rendezvous = new InstallRendezvous(parties: 2, TimeSpan.FromSeconds(2));
        await using var lockProviderA = new SharedMutexes(DbName);
        await using var lockProviderB = new SharedMutexes(DbName);
        var replicaA = Replica(DbName, ensureFresh: true, lockProviderA, inner => new RendezvousConfigWrite(inner, rendezvous));
        var replicaB = Replica(DbName, ensureFresh: false, lockProviderB, inner => new RendezvousConfigWrite(inner, rendezvous));
        SeedRelease(replicaA.Db, "1.0.0", createRepository: true);
        SeedRelease(replicaA.Db, "2.0.0", createRepository: false);
        var instanceId = await SeedInstanceAsync(replicaA.Db);

        var completed = new ConcurrentQueue<string>();
        var failures = await Task.WhenAll(
            InstallAsync(replicaA, "1.0.0", instanceId, completed),
            InstallAsync(replicaB, "2.0.0", instanceId, completed));

        failures.Should().AllSatisfy(failure => failure.Should().BeNull(
            "two concurrent installs of one plugin type must serialise; racing them into the grant's "
            + "(RepositoryId, PluginTypeId) unique index surfaces as a 23505 the operator sees as a 500"));
        await using var verify = TestDbContextFactory.Create(DbName, ensureFresh: false);
        var grants = await verify.PluginGrants.AsNoTracking().Where(g => g.RepositoryId == repoId).ToListAsync();
        grants.Should().ContainSingle("the two installs share ONE (repository, plugin type) grant row");
        grants[0].InstalledVersion.Should().Be(completed.Last(),
            "serialised installs leave the version of whichever one finished LAST");
        (await verify.PluginInstances.AsNoTracking().CountAsync(p => p.PluginTypeId == PluginTypeId))
            .Should().Be(1, "both installs share the operator's one instance row; neither may mint another");
    }

    [Fact]
    public async Task The_install_lock_lives_in_postgres_where_a_peer_replica_can_see_it()
    {
        const string DbName = "plugin_install_identity_lock_reach";
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lockProvider = new SharedMutexes(DbName);
        var replica = Replica(DbName, ensureFresh: true, lockProvider, inner => new ParkingConfigWrite(inner, parked, release));
        SeedRelease(replica.Db, "1.0.0", createRepository: true);
        var instanceId = await SeedInstanceAsync(replica.Db);

        var install = InstallAsync(replica, "1.0.0", instanceId, new ConcurrentQueue<string>());
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await using var peer = new SharedMutexes(DbName);
        var lockKey = PluginInstallLocks.InstallLockKey(repoId, PluginTypeId);
        try
        {
            (await peer.TryAcquireAsync(lockKey)).Should().BeNull(
                "an install in flight must hold its identity's lock where another replica contends for it");
        }
        finally
        {
            release.TrySetResult();
        }

        (await install).Should().BeNull("the parked install must still complete normally");
        var afterInstall = await peer.TryAcquireAsync(lockKey);
        afterInstall.Should().NotBeNull("a finished install must release the identity's lock");
        await afterInstall!.DisposeAsync();
    }

    private sealed record ReplicaRig(ReeveDbContext Db, PluginRepositoryService Service);

    private async Task<Exception?> InstallAsync(ReplicaRig replica, string version, Guid instanceId, ConcurrentQueue<string> completed)
    {
        try
        {
            await replica.Service.InstallAsync(
                actorId, repoId,
                new InstallPluginFromRepositoryRequest(
                    version, "Racer", IsEnabled: false,
                    Config: new Dictionary<string, string> { ["seed"] = version },
                    AcknowledgedAnomalies: ["unsigned_install"],
                    InstanceId: instanceId),
                cancellationToken: CancellationToken.None);
            completed.Enqueue(version);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<Guid> SeedInstanceAsync(ReeveDbContext db)
    {
        var instance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Racer", false, DateTimeOffset.UtcNow);
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private void SeedRelease(ReeveDbContext db, string version, bool createRepository)
    {
        var major = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        var framework = $"net{major}.0";
        var dll = Assembly("Racer" + version.Replace('.', '_'), major);
        var dllHash = Hex(dll);
        var manifest = $$"""
        {"pluginTypeId":"{{PluginTypeId}}","version":"{{version}}","displayName":"Racer","dllAssetName":"{{Entry}}","declared":{{Reeve.Tests.Shared.PluginFixtureEntry.DeclaredSection}},"builds":[{"targetFramework":"{{framework}}","sha256":"{{dllHash}}","minSdkVersion":"1.4.0"}]}
        """;
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{framework}/{Entry}") { DataStream = new MemoryStream(dll) });
        var layer = output.ToArray();
        var digest = Hex(layer);
        layers[digest] = layer;
        if (createRepository)
            db.PluginRepositories.Add(new PluginRepository(
                repoId, $"{OciHost}/racer", "Racer", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, manifest, $"{OciHost}/racer:{version}", digest, false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private ReplicaRig Replica(
        string dbName, bool ensureFresh, IClusterMutexProvider locks,
        Func<IInstanceConfigWriteCoordinator, IInstanceConfigWriteCoordinator> decorate)
    {
        var db = TestDbContextFactory.Create(dbName, ensureFresh: ensureFresh);
        disposables.Add(db);
        if (ensureFresh)
            TestPoolRows.AddDefault(db);
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var oci = Substitute.For<IOciArtifactClient>();
        oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(layers.Single(pair => call.ArgAt<string>(1).Contains(pair.Key, StringComparison.OrdinalIgnoreCase)).Value));
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            CustomPluginsDirectory = Path.Combine(root, Guid.NewGuid().ToString("N")),
            InstallLockWaitSeconds = 120,
        });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var settingsStore = IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null));

        var service = new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            settingsStore,
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            locks,
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            nativeRegistrar,
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance),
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
            rollFleet: Substitute.For<IPluginRollFleetGate>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: decorate(new EfInstanceConfigWriteCoordinator(db)),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: Substitute.For<ITrustedKeysRevalidationSignal>(),
            indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
        return new ReplicaRig(db, service);
    }

    private static byte[] Assembly(string name, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class InstallRendezvous(int parties, TimeSpan timeout)
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref arrived) >= parties)
                all.TrySetResult();

            await Task.WhenAny(all.Task, Task.Delay(timeout));
        }
    }

    private sealed class RendezvousConfigWrite(IInstanceConfigWriteCoordinator inner, InstallRendezvous rendezvous)
        : IInstanceConfigWriteCoordinator
    {
        public async Task ExecuteAsync(
            Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            await inner.ExecuteAsync(instanceId, write, cancellationToken);
            await rendezvous.ArriveAsync();
        }
    }

    private sealed class ParkingConfigWrite(
        IInstanceConfigWriteCoordinator inner, TaskCompletionSource parked, TaskCompletionSource release)
        : IInstanceConfigWriteCoordinator
    {
        public async Task ExecuteAsync(
            Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            await inner.ExecuteAsync(instanceId, write, cancellationToken);
            parked.TrySetResult();
            await release.Task;
        }
    }
}

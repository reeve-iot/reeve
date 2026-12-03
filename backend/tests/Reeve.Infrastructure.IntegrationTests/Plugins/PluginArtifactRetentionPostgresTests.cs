using System.Security.Cryptography;
using System.Text.Json;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Testing;
using Reeve.Workloads.Testing;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginArtifactRetentionPostgresTests
{
    private const string PluginTypeId = "acme-agent";
    private const string OtherPluginTypeId = "other-agent";

    private static readonly byte[] ArtifactBytes = [7, 11, 13, 17];

    private static readonly string ArtifactDigest =
        Convert.ToHexString(SHA256.HashData(ArtifactBytes)).ToLowerInvariant();

    private static readonly string SharedDigest = new('a', 64);
    private static readonly string InFlightDigest = new('b', 64);

    private static readonly DateTimeOffset Now = new(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset LongSettled = Now.AddDays(-30);

    private const string PluginArtifactRetainedAction = "plugin.type.artifact_retained";

    [Fact]
    public async Task Uninstall_deletes_the_object_from_real_object_storage()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Uninstall_deletes_the_object_from_real_object_storage));
        var store = CreateArtifactStore(db);
        await store.PutAsync(ArtifactDigest, ArtifactBytes, CancellationToken.None);

        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();

        await CreateService(db, store).UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(ArtifactDigest, CancellationToken.None)).Should().BeNull(
            "the reference read, the metadata read behind the grace period and the delete all have to be "
            + "operations this database actually performs, which no in-memory provider can show");
    }

    [Fact]
    public async Task An_object_a_second_record_still_names_survives_a_real_query()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(An_object_a_second_record_still_names_survives_a_real_query));
        var store = CreateArtifactStore(db);
        await store.PutAsync(ArtifactDigest, ArtifactBytes, CancellationToken.None);

        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        db.PluginInstallations.Add(NewInstallation(OtherPluginTypeId));
        await db.SaveChangesAsync();

        await CreateService(db, store).UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(ArtifactDigest, CancellationToken.None)).Should().NotBeNull(
            "the surviving record names the same digest, and the key is the content hash so both plugins are "
            + "served by the one object");
    }

    [Fact]
    public async Task An_object_written_inside_the_grace_period_survives()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(An_object_written_inside_the_grace_period_survives));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, Now.AddSeconds(-30)));
        var service = CreateService(db, store, new StubLockProvider(), now: Now);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().NotBeNull(
            "an install from another repository put these same bytes moments ago and has not committed its "
            + "record yet, so absence of a reference proves nothing about them");
    }

    [Fact]
    public async Task The_pre_delete_re_check_aborts_when_a_reference_reappeared()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_pre_delete_re_check_aborts_when_a_reference_reappeared));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, LongSettled));

        var lockProvider = new StubLockProvider(onAcquire: async () =>
        {
            db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
            await db.SaveChangesAsync();
        });

        var service = CreateService(db, store, lockProvider, now: Now);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        lockProvider.RequestedKeys.Should().ContainSingle("the reference has to reappear between the two reads");
        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().NotBeNull(
            "a reference that appeared after the candidate was picked is a plugin someone has just installed, "
            + "and deleting its artifact leaves a record whose object no replica can obtain");
    }

    [Fact]
    public async Task The_intercepted_update_window_keeps_its_artifact()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_intercepted_update_window_keeps_its_artifact));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, LongSettled), (InFlightDigest, LongSettled));
        var service = CreateService(db, store, new StubLockProvider(), now: Now);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().BeNull(
            "the digest the removed record named is the one this uninstall freed");
        (await store.GetAsync(InFlightDigest, CancellationToken.None)).Should().NotBeNull(
            "the candidate the orchestrator is about to swap in has no record by design, and reaping every "
            + "unreferenced object would take it minutes before the commit that would have named it");
    }

    [Fact]
    public async Task A_migrating_backend_completes_the_uninstall_and_records_the_retained_object()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_migrating_backend_completes_the_uninstall_and_records_the_retained_object));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = new MigratingArtifactStore(await StoreHolding((SharedDigest, LongSettled)));
        var entries = new List<ApplicationAuditEntry>();
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter
            .WriteAsync(Arg.Do<ApplicationAuditEntry>(entries.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var service = CreateService(db, store, new StubLockProvider(), now: Now, auditWriter: auditWriter);

        var act = () => service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        await act.Should().NotThrowAsync(
            "the records are gone before the object delete runs, so failing here reports a plugin as broken "
            + "when nothing is wrong with it and nothing can be retried into a different answer");

        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync()).Should().Be(0,
            "a swallowed storage refusal does not put the installation record back");

        var retained = entries.Should().ContainSingle(e => e.Action == PluginArtifactRetainedAction).Subject;
        var metadata = JsonSerializer.Serialize(retained.Metadata);
        metadata.Should().Contain(SharedDigest,
            "an operator can only reclaim the object left behind if the record says which object it is");
        metadata.Should().Contain("artifact_store_migrating",
            "the reason separates a temporary migration from a storage fault an operator would chase");
    }

    [Fact]
    public async Task A_storage_fault_completes_the_uninstall_and_records_the_retained_object()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_storage_fault_completes_the_uninstall_and_records_the_retained_object));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = new RefusingArtifactStore(
            await StoreHolding((SharedDigest, LongSettled)), new InvalidOperationException("backend unreachable"));
        var entries = new List<ApplicationAuditEntry>();
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter
            .WriteAsync(Arg.Do<ApplicationAuditEntry>(entries.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var service = CreateService(db, store, new StubLockProvider(), now: Now, auditWriter: auditWriter);

        var act = () => service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        await act.Should().NotThrowAsync(
            "the records went before the object did, so the removal is already durable and cannot be undone "
            + "by reporting it as failed");

        var retained = entries.Should().ContainSingle(e => e.Action == PluginArtifactRetainedAction).Subject;
        JsonSerializer.Serialize(retained.Metadata).Should().Contain("artifact_delete_failed",
            "a fault an operator has to investigate must not read as the migration that clears by itself");
    }

    [Fact]
    public async Task It_leaves_the_object_and_says_so_when_the_install_lock_stays_taken()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(It_leaves_the_object_and_says_so_when_the_install_lock_stays_taken));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, LongSettled));
        var entries = new List<ApplicationAuditEntry>();
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter
            .WriteAsync(Arg.Do<ApplicationAuditEntry>(entries.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var logger = new WarningCollector();
        var service = CreateService(
            db, store, new StubLockProvider(grant: false), now: Now, auditWriter: auditWriter,
            options: new PluginsOptions { RetentionLockWaitSeconds = 0 }, logger: logger);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().NotBeNull(
            "the lock is held by an install of this very plugin, so the reference read is a snapshot of a "
            + "state that is being rewritten as it is read");
        logger.Warnings.Should().ContainSingle(w => w.Contains("stayed taken") && w.Contains(SharedDigest));
        var retained = entries.Should().ContainSingle(e => e.Action == PluginArtifactRetainedAction).Subject;
        JsonSerializer.Serialize(retained.Metadata).Should().Contain("install_lock_held").And.Contain(SharedDigest);
    }

    [Fact]
    public async Task It_waits_for_the_install_lock_and_then_deletes_the_object()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(It_waits_for_the_install_lock_and_then_deletes_the_object));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, LongSettled));
        var locks = new StubLockProvider(deny: 2);
        var service = CreateService(
            db, store, locks, now: Now, options: new PluginsOptions { RetentionLockWaitSeconds = 30 });

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        locks.RequestedKeys.Should().HaveCountGreaterThanOrEqualTo(3, "two refusals are waited out, the third attempt is granted");
        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().BeNull(
            "a lock that frees up inside the wait is a pass that can run");
    }

    [Fact]
    public async Task A_cancelled_request_does_not_skip_the_eviction_the_tombstone_or_the_reclaim()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_cancelled_request_does_not_skip_the_eviction_the_tombstone_or_the_reclaim));
        db.PluginInstallations.Add(NewInstallation(PluginTypeId, SharedDigest));
        await db.SaveChangesAsync();

        var store = await StoreHolding((SharedDigest, LongSettled));
        var reconciler = Substitute.For<Reeve.Infrastructure.Plugins.Wasm.IWasmRegistryReconciler>();
        reconciler.Evict(Arg.Any<string>()).Returns(true);

        using var request = new CancellationTokenSource();
        var evictedWhenWaitBegan = false;
        var tombstonedWhenWaitBegan = false;
        var recordGoneWhenWaitBegan = false;
        var locks = new StubLockProvider(deny: 1, onAcquire: async () =>
        {
            evictedWhenWaitBegan |= reconciler.ReceivedCalls().Any();
            tombstonedWhenWaitBegan |= await db.PluginUninstallTombstones.AsNoTracking().AnyAsync(t => t.TypeId == PluginTypeId.ToLower());
            recordGoneWhenWaitBegan |= !await db.PluginInstallations.AsNoTracking().AnyAsync(i => i.PluginTypeId == PluginTypeId);
            request.Cancel();
        });
        var service = CreateService(
            db, store, locks, now: Now, options: new PluginsOptions { RetentionLockWaitSeconds = 30 },
            wasmRegistryReconciler: reconciler);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, request.Token);

        evictedWhenWaitBegan.Should().BeTrue("the wait comes after the eviction");
        recordGoneWhenWaitBegan.Should().BeTrue("the record is what a peer's generation reads, committed before the wait");
        tombstonedWhenWaitBegan.Should().BeTrue("the tombstone tells a peer the type is uninstalled, committed before the wait");
        (await store.GetAsync(SharedDigest, CancellationToken.None)).Should().BeNull(
            "the request being gone does not make an object nothing names worth keeping");
    }

    [Fact]
    public async Task Uninstall_frees_every_stored_release_of_the_type_and_not_a_digest_another_plugin_names()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Uninstall_frees_every_stored_release_of_the_type_and_not_a_digest_another_plugin_names));
        var older = new string('1', 64);
        var kept = new string('2', 64);
        var installed = new string('3', 64);
        var other = new string('4', 64);
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"registry.example/reeve/{repositoryId:N}", "repo", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "1.0.0", PluginTypeId, older));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "1.1.0", PluginTypeId, kept));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "1.2.0", PluginTypeId, installed));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "2.0.0", OtherPluginTypeId, kept));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "2.1.0", OtherPluginTypeId, other));
        var record = new PluginInstallation(repositoryId, PluginTypeId, "1.2.0", Guid.NewGuid(), DateTimeOffset.UtcNow);
        record.SetArtifactSnapshot(installed, "{}");
        db.PluginInstallations.Add(record);
        await db.SaveChangesAsync();

        var store = await StoreHolding((older, LongSettled), (kept, LongSettled), (installed, LongSettled), (other, LongSettled));
        var service = CreateService(db, store, new StubLockProvider(), now: Now);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await store.GetAsync(older, CancellationToken.None)).Should().BeNull("a release of the type nothing else names");
        (await store.GetAsync(installed, CancellationToken.None)).Should().BeNull("the digest the record named");
        (await store.GetAsync(kept, CancellationToken.None)).Should().NotBeNull(
            "another plugin's release names these bytes, and identical bytes share one key");
        (await store.GetAsync(other, CancellationToken.None)).Should().NotBeNull(
            "a release of another type is not this uninstall's to free");
    }

    [Fact]
    public async Task Uninstall_frees_the_releases_of_the_type_whatever_casing_the_caller_typed()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Uninstall_frees_the_releases_of_the_type_whatever_casing_the_caller_typed));
        var older = new string('1', 64);
        var installed = new string('3', 64);
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"registry.example/reeve/{repositoryId:N}", "repo", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "1.0.0", PluginTypeId, older));
        db.PluginRepositoryReleases.Add(NewRelease(repositoryId, "1.2.0", PluginTypeId, installed));
        var record = new PluginInstallation(repositoryId, PluginTypeId, "1.2.0", Guid.NewGuid(), DateTimeOffset.UtcNow);
        record.SetArtifactSnapshot(installed, "{}");
        db.PluginInstallations.Add(record);
        await db.SaveChangesAsync();

        var store = await StoreHolding((older, LongSettled), (installed, LongSettled));
        var service = CreateService(db, store, new StubLockProvider(), now: Now);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId.ToUpperInvariant(), CancellationToken.None);

        (await store.GetAsync(older, CancellationToken.None)).Should().BeNull("the record's spelling finds the releases");
        (await store.GetAsync(installed, CancellationToken.None)).Should().BeNull("the digest the record named");
    }

    private static PluginRepositoryRelease NewRelease(Guid repositoryId, string version, string pluginTypeId, string digest) =>
        new(Guid.NewGuid(), repositoryId, version, DateTimeOffset.UnixEpoch,
            JsonSerializer.Serialize(new { pluginTypeId, version }), "oci://registry.example/reeve/x", digest, false, DateTimeOffset.UnixEpoch);

    private static async Task<TestPluginArtifactStore> StoreHolding(params (string Digest, DateTimeOffset WrittenUtc)[] objects)
    {
        var store = new TestPluginArtifactStore();
        foreach (var (digest, writtenUtc) in objects)
        {
            await store.PutAsync(digest, [1, 2, 3], CancellationToken.None);
            store.SetLastWrittenUtc(digest, writtenUtc);
        }

        return store;
    }

    private static PluginInstallation NewInstallation(string pluginTypeId, string? digest = null)
    {
        var installation = new PluginInstallation(
            Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow);
        installation.SetArtifactSnapshot(digest ?? ArtifactDigest, "{}");
        return installation;
    }

    private static IPluginArtifactStore CreateArtifactStore(ReeveDbContext db)
    {
        var backend = new DatabaseObjectStorageBackend(
            db, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());
        return new PluginArtifactStore(
            TestObjectStorageProviderHelpers.CreateProvider(backend).ForCore("plugin-artifacts"));
    }

    private static PluginManagementService CreateService(
        ReeveDbContext db,
        IPluginArtifactStore store,
        IClusterMutexProvider? lockProvider = null,
        DateTimeOffset? now = null,
        IAuditWriter? auditWriter = null,
        PluginsOptions? options = null,
        ILogger<PluginManagementService>? logger = null,
        Reeve.Infrastructure.Plugins.Wasm.IWasmRegistryReconciler? wasmRegistryReconciler = null)
    {
        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(now ?? DateTimeOffset.UtcNow.AddHours(1));

        var authorizationService = Substitute.For<IAuthorizationService>();
        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IPluginAssemblyChangeStore>(),
            auditWriter ?? Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            authorizationService,
            systemClock,
            new SingleValueOptionsMonitor<PluginsOptions>(options ?? new PluginsOptions()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            artifactStore: store,
            logger: logger,
            wasmRegistryReconciler: wasmRegistryReconciler,
            distributedLockProvider: lockProvider ?? new StubLockProvider(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>());
    }

    private sealed class WarningCollector : ILogger<PluginManagementService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class SingleValueOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubLockProvider(Func<Task>? onAcquire = null, bool grant = true, int deny = 0) : IClusterMutexProvider
    {
        private int denied;

        public List<string> RequestedKeys { get; } = [];

        public async Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            RequestedKeys.Add(lockKey);
            if (onAcquire is not null)
            {
                await onAcquire();
            }

            return grant && denied++ >= deny ? new Handle() : null;
        }

        private sealed class Handle : IClusterMutex
        {
            public string Key => "stub";

            public string Token => "stub";

            public CancellationToken Lost => CancellationToken.None;

            public TimeSpan RemainingValidity { get; set; } = TimeSpan.FromSeconds(27);

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class MigratingArtifactStore(IPluginArtifactStore inner)
        : RefusingArtifactStore(inner, new ObjectStorageMigrationInProgressException());

    private class RefusingArtifactStore(IPluginArtifactStore inner, Exception refusal) : IPluginArtifactStore
    {
        public long MaxArtifactBytes => inner.MaxArtifactBytes;

        public Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default)
            => inner.PutAsync(digest, content, cancellationToken);

        public Task<byte[]?> GetAsync(string digest, CancellationToken cancellationToken = default)
            => inner.GetAsync(digest, cancellationToken);

        public Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default)
            => inner.GetLastWrittenUtcAsync(digest, cancellationToken);

        public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default)
            => throw refusal;
    }
}

using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageSwitchAcrossReplicasTests : IDisposable
{
    private const string Namespace = ObjectStorageReplica.Namespace;
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("payload");
    private static readonly TimeSpan HeldLongEnough = TimeSpan.FromMilliseconds(1500);

    private readonly string _fsRoot;

    public ObjectStorageSwitchAcrossReplicasTests()
    {
        _fsRoot = Path.Combine(Path.GetTempPath(), "fs-switch-replicas", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fsRoot);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_fsRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_peer_refuses_writes_as_soon_as_a_switch_commits_on_another_replica(bool managed)
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_peer_refuses_writes_as_soon_as_a_switch_commits_on_another_replica) + managed);
        await using var a = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        await b.PutAsync("before", Payload);

        await a.StartSwitchToFsAsync(_fsRoot);

        var write = async () => await b.PutAsync("during", Payload);
        await write.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        (await b.GetAsync("before")).Should().Equal(Payload, "reads keep serving the source during a migration");
    }

    [Fact]
    public async Task A_write_in_flight_on_a_peer_when_the_switch_starts_reaches_the_target()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_write_in_flight_on_a_peer_when_the_switch_starts_reaches_the_target));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);

        b.Hold.ArmWrites();
        var inFlight = b.PutAsync("in-flight", Payload);
        await b.Hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var id = await a.StartSwitchToFsAsync(_fsRoot);
        var run = a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);
        await Task.Delay(HeldLongEnough);
        run.IsCompleted.Should().BeFalse("the engine may not snapshot the source while a peer is still writing to it");
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Pending);

        b.Hold.Release();
        await inFlight;
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        (await a.Fs.GetMetadataAsync(Namespace, "in-flight", CancellationToken.None))
            .Should().NotBeNull("the write the peer had begun must be part of what was copied");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Purge_is_refused_until_a_peer_still_reading_the_source_has_moved_to_the_target(bool managed)
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Purge_is_refused_until_a_peer_still_reading_the_source_has_moved_to_the_target) + managed);
        await using var a = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        await b.PutAsync("copied", Payload);
        await a.WriteFsDirectlyAsync("copied", Payload);
        var id = await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Cutover);

        b.Hold.ArmReads();
        var read = b.GetAsync("copied");
        await b.Hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var run = a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);
        await Task.Delay(HeldLongEnough);
        run.IsCompleted.Should().BeFalse("the cutover waits for the peer's operation on the source");
        var purgeWhileReading = async () => await a.PurgeAsync();
        await purgeWhileReading.Should().ThrowAsync<StorageProviderRefusedException>();

        b.Hold.Release();
        (await read).Should().Equal(Payload);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        (await a.PurgeAsync()).Should().Be(1);
        var again = async () => await a.PurgeAsync();
        (await again.Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be("storage_purge_nothing_to_purge");
        (await b.GetAsync("copied")).Should().Equal(Payload, "the peer now reads the target");
        await b.PutAsync("after", Payload);
        (await a.Fs.GetMetadataAsync(Namespace, "after", CancellationToken.None))
            .Should().NotBeNull("the peer writes to the target although its own hint still names the source");
        b.Cache.ActiveBackend.Should().Be("fs", "the peer's hint follows what its operations read");
    }

    [Fact]
    public async Task A_migration_write_refusal_does_not_recycle_the_storage_pool()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_migration_write_refusal_does_not_recycle_the_storage_pool));
        var recovery = Substitute.For<IObjectStorageConnectionRecovery>();
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot, connectionRecovery: recovery);
        db.ObjectStorageMigrations.Add(ObjectStorageReplica.NewMigration(ObjectStorageMigrationStatus.Pending));
        await db.SaveChangesAsync();

        var write = () => replica.PutAsync("refused-write", [1, 2, 3]);
        await write.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();

        await recovery.DidNotReceive().UnlockAdvisoryLocksAsync(Arg.Any<DbContext>());
        recovery.DidNotReceive().ClearPool(Arg.Any<DbContext>());
    }

    [Fact]
    public async Task Purge_refuses_when_a_stale_history_row_names_the_active_backend_as_source()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Purge_refuses_when_a_stale_history_row_names_the_active_backend_as_source));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot);
        await replica.PutAsync("must-survive", Payload);
        await replica.InsertMigrationAsync(ObjectStorageMigrationStatus.Done, activeBackendAfter: "db");

        var purge = () => replica.PurgeAsync();
        await purge.Should().ThrowAsync<StorageProviderRefusedException>();

        (await replica.GetAsync("must-survive")).Should().Equal(Payload);
    }

    [Fact]
    public async Task An_operation_the_cutover_made_wait_uses_the_backend_the_cutover_committed()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_operation_the_cutover_made_wait_uses_the_backend_the_cutover_committed));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        await b.PutAsync("warm", Payload);

        using var scope = a.Services.CreateScope();
        var cutoverDb = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var tx = await cutoverDb.Database.BeginTransactionAsync())
        {
            await cutoverDb.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended('{ObjectStorageAuthority.GateLockName}', 0))");
            await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>().SetAsync(
                MigrationStatusCache.RuntimeSettingsCategory, MigrationStatusCache.ActiveBackendKey, "fs", sensitive: false);
            cutoverDb.ObjectStorageMigrations.Add(ObjectStorageReplica.NewMigration(ObjectStorageMigrationStatus.Done));
            await cutoverDb.SaveChangesAsync();

            var waiting = b.PutAsync("waited", Payload);
            await Task.Delay(HeldLongEnough);
            waiting.IsCompleted.Should().BeFalse("the write waits for the cutover's barrier");

            await tx.CommitAsync();
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        }

        (await a.Fs.GetMetadataAsync(Namespace, "waited", CancellationToken.None))
            .Should().NotBeNull("a write released by the cutover must land on the backend it committed");
    }

    [Fact]
    public async Task A_peer_that_never_releases_postpones_the_claim_without_failing_the_migration()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_peer_that_never_releases_postpones_the_claim_without_failing_the_migration));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        a.Engine.BarrierLockTimeout = TimeSpan.FromSeconds(1);

        b.Hold.ArmWrites();
        var stuck = b.PutAsync("stuck", Payload);
        await b.Hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var id = await a.StartSwitchToFsAsync(_fsRoot);

        await a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Pending, "a postponed claim is retried, not failed");

        b.Hold.Release();
        await stuck;
        await a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
    }

    [Fact]
    public async Task A_peer_whose_session_dies_mid_database_write_neither_holds_up_the_switch_nor_lands_the_write()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_peer_whose_session_dies_mid_database_write_neither_holds_up_the_switch_nor_lands_the_write));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);

        b.Hold.ArmWrites();
        var orphan = b.PutAsync("orphan", Payload);
        await b.Hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var id = await a.StartSwitchToFsAsync(_fsRoot);

        (await a.TerminateGateHoldersAsync()).Should().Be(1);
        await a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);

        b.Hold.Release();
        var landed = async () => await orphan;
        await landed.Should().ThrowAsync<Exception>("a write whose gate session died is never acknowledged");
        (await b.GetAsync("orphan")).Should().BeNull("nor is it on the backend the cluster now uses");
    }

    [Fact]
    public async Task A_replica_that_starts_mid_copy_refuses_writes_and_reads_the_source()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_replica_that_starts_mid_copy_refuses_writes_and_reads_the_source));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.PutAsync("before", Payload);
        await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Copying);

        await using var late = ObjectStorageReplica.Build(db, _fsRoot);

        var write = async () => await late.PutAsync("during", Payload);
        await write.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        (await late.GetAsync("before")).Should().Equal(Payload);
        (await a.Fs.GetMetadataAsync(Namespace, "before", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_purge_and_claim_exclude_one_another()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Switch_purge_and_claim_exclude_one_another));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        a.Engine.BarrierLockTimeout = TimeSpan.FromSeconds(1);
        await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Done, activeBackendAfter: "fs");

        using var holderScope = a.Services.CreateScope();
        var holder = holderScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended('{ObjectStorageAuthority.MigrationMutexName}', 0))");

            var purge = async () => await a.PurgeAsync();
            (await purge.Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be("storage_busy");
            var switchBack = async () => await a.StartSwitchAsync("db");
            (await switchBack.Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be("storage_busy");

            var pending = await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Pending);
            await a.Engine.RunAsync(pending, new TestOwnedContext(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            (await a.StatusAsync(pending)).Should().Be(ObjectStorageMigrationStatus.Pending,
                "a claim waits for a purge rather than copying into the backend it empties");
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task Storage_calls_during_a_drain_neither_queue_behind_it_nor_take_the_applications_connections()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Storage_calls_during_a_drain_neither_queue_behind_it_nor_take_the_applications_connections));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot, mainPoolSize: 1);
        await b.PutAsync("before", Payload);
        a.Engine.BarrierLockTimeout = TimeSpan.FromSeconds(20);

        b.Hold.ArmWrites();
        var slow = b.PutAsync("slow", Payload);
        await b.Hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var id = await a.StartSwitchToFsAsync(_fsRoot);
        var run = a.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);
        await Task.Delay(HeldLongEnough);

        (await b.GetAsync("before").WaitAsync(TimeSpan.FromSeconds(3)))
            .Should().Equal(Payload, "a read while the claim waits for a slow write is not made to wait behind the claim");
        using (var scope = b.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations.AnyAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5)))
                .Should().BeTrue("the slow write holds none of the connections the rest of the application uses");
        }

        run.IsCompleted.Should().BeFalse("the claim still waits for the write in flight");
        b.Hold.Release();
        await slow;
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
    }

    [Fact]
    public async Task A_storage_call_is_refused_rather_than_left_waiting_while_the_barrier_is_held_exclusively()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_storage_call_is_refused_rather_than_left_waiting_while_the_barrier_is_held_exclusively));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot, sharedWaitTimeout: TimeSpan.FromSeconds(1));
        await b.PutAsync("warm", Payload);

        using var scope = a.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended('{ObjectStorageAuthority.GateLockName}', 0))");

            var read = b.GetAsync("warm");
            var bounded = async () => await read.WaitAsync(TimeSpan.FromSeconds(10));
            await bounded.Should().ThrowAsync<ObjectStorageMigrationInProgressException>(
                "a caller gets an answer it can retry on instead of waiting as long as the holder keeps the barrier");
            await tx.RollbackAsync();
        }

        (await b.GetAsync("warm")).Should().Equal(Payload);
    }

    [Fact]
    public async Task Keys_listed_on_the_database_backend_can_be_read_back_inside_the_loop()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Keys_listed_on_the_database_backend_can_be_read_back_inside_the_loop));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.PutAsync("one", Payload);
        await a.PutAsync("two", Payload);

        using var scope = a.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore(ObjectStorageReplica.Subsystem);
        var listed = new List<string>();
        await foreach (var key in storage.ListKeysAsync())
        {
            (await storage.GetBytesAsync(key)).Should().Equal(Payload);
            listed.Add(key);
        }

        listed.Should().BeEquivalentTo(new[] { "one", "two" });
    }

    [Fact]
    public async Task The_storage_health_probe_writes_nothing_while_a_migration_runs()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_storage_health_probe_writes_nothing_while_a_migration_runs));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Copying);

        a.Hold.ArmWrites();
        var state = await a.GetBackendStateAsync().WaitAsync(TimeSpan.FromSeconds(10));

        state.Health.Ok.Should().BeTrue(state.Health.Error);
        a.Hold.Entered.IsCompleted.Should().BeFalse("the probe may not write to the backend being copied");
    }

    [Fact]
    public async Task A_lagging_peer_reports_and_switches_from_the_backend_the_cluster_uses()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_lagging_peer_reports_and_switches_from_the_backend_the_cluster_uses));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        var first = await a.StartSwitchToFsAsync(_fsRoot);
        await a.Engine.RunAsync(first, new TestOwnedContext(), CancellationToken.None);
        b.Cache.ActiveBackend.Should().Be("db", "the peer has served nothing since, so its hint is stale");

        (await b.GetBackendStateAsync()).ActiveBackend.Should().Be("fs");

        var back = await b.StartSwitchAsync("db");
        using var scope = a.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .ObjectStorageMigrations.AsNoTracking().SingleAsync(m => m.Id == back);
        row.SourceBackend.Should().Be("fs", "the copy must start from the backend that holds the data");
    }
}

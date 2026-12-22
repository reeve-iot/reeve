using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageSwitchAcrossReplicasTests : IDisposable
{
    private const string Namespace = ObjectStorageReplica.Namespace;
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("payload");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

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
    public async Task During_a_switch_every_replica_refuses_writes_and_reads_the_source_and_afterwards_uses_the_target(bool managed)
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(During_a_switch_every_replica_refuses_writes_and_reads_the_source_and_afterwards_uses_the_target) + managed);
        await using var a = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot, managed: managed);
        a.Peers.Add(b);
        await b.PutAsync("before", Payload);

        var id = await a.StartSwitchAsync("fs");
        a.Hold.ArmReads();
        var run = a.Engine.RunAsync(id, CancellationToken.None);
        await a.Hold.Entered.WaitAsync(Limit);

        foreach (var replica in new[] { a, b })
        {
            await replica.Awaiting(r => r.PutAsync("during", Payload)).Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        }

        (await b.GetAsync("before")).Should().Equal(Payload, "reads keep serving the source during a switch");
        (await a.Awaiting(r => r.PurgeAsync()).Should().ThrowAsync<StorageProviderRefusedException>())
            .Which.Code.Should().Be("storage_purge_nothing_to_purge");

        a.Hold.Release();
        await run.WaitAsync(Limit);
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        a.Time.Waits.Should().Contain(ObjectStorageMigrationEngine.WritesInFlight);
        a.Bus.Published.Should().Contain(message => message.Channel == ClusterChannels.ObjectStorageStateChanged);

        await b.States.ReloadAsync(CancellationToken.None);
        (await a.PurgeAsync()).Should().Be(1);
        (await b.GetAsync("before")).Should().Equal(Payload, "the peer now reads the target");
        await b.PutAsync("after", Payload);
        (await a.Fs.GetMetadataAsync(Namespace, "after", CancellationToken.None)).Should().NotBeNull();
        Directory.EnumerateFiles(_fsRoot).Should().BeEmpty("the file the replicas looked for is gone after their answers");
    }

    [Fact]
    public async Task A_write_in_flight_on_a_peer_when_the_switch_starts_reaches_the_target()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_write_in_flight_on_a_peer_when_the_switch_starts_reaches_the_target));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        a.Peers.Add(b);
        b.Hold.ArmWrites();
        var inFlight = b.PutAsync("in-flight", Payload);
        await b.Hold.Entered.WaitAsync(Limit);
        var id = await a.StartSwitchAsync("fs");
        a.Time.DuringWait = async () =>
        {
            b.Hold.Release();
            await inFlight;
        };

        await a.Engine.RunAsync(id, CancellationToken.None).WaitAsync(Limit);

        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        (await a.Fs.GetMetadataAsync(Namespace, "in-flight", CancellationToken.None))
            .Should().NotBeNull("the write the peer had begun must be part of what was copied");
    }

    [Fact]
    public async Task A_write_that_ends_after_the_wait_fails_the_switch_instead_of_being_lost()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_write_that_ends_after_the_wait_fails_the_switch_instead_of_being_lost));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        a.Peers.Add(b);
        await a.PutAsync("before", Payload);
        b.Hold.ArmWrites();
        var late = b.PutAsync("late", Payload);
        await b.Hold.Entered.WaitAsync(Limit);
        var id = await a.StartSwitchAsync("fs");
        a.Hold.ArmReads();
        var run = a.Engine.RunAsync(id, CancellationToken.None);
        await a.Hold.Entered.WaitAsync(Limit);
        b.Hold.Release();
        await late;

        a.Hold.Release();
        await run.WaitAsync(Limit);

        var row = await a.RowAsync(id);
        row.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        row.Error.Should().Contain("late");
        (await a.GetAsync("late")).Should().Equal(Payload);
        await a.PutAsync("again", Payload);
    }

    public static TheoryData<string> PeersThatStopASwitch() => ["cannot-read", "gone", "no-answer"];

    [Theory]
    [MemberData(nameof(PeersThatStopASwitch))]
    public async Task A_peer_that_cannot_take_part_fails_the_switch_and_is_named(string peer)
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_peer_that_cannot_take_part_fails_the_switch_and_is_named) + peer);
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.PutAsync("before", Payload);
        a.Peers.Add("attic", peer switch
        {
            "cannot-read" => new ReplicaAnswer<StorageSwitchReadiness>.Answered(new StorageSwitchReadiness.CannotRead("no such folder")),
            "gone" => new ReplicaAnswer<StorageSwitchReadiness>.Gone(),
            _ => new ReplicaAnswer<StorageSwitchReadiness>.NoAnswer(),
        });
        var id = await a.StartSwitchAsync("fs");

        await a.Engine.RunAsync(id, CancellationToken.None).WaitAsync(Limit);

        var row = await a.RowAsync(id);
        row.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        row.Error.Should().Contain("'attic'");
        (await a.Fs.GetMetadataAsync(Namespace, "before", CancellationToken.None)).Should().BeNull("nothing was copied");
        Directory.EnumerateFiles(_fsRoot).Should().BeEmpty();
        await a.PutAsync("after", Payload);
    }

    [Fact]
    public async Task A_run_stopped_in_the_middle_and_started_again_on_a_peer_ends_with_an_exact_copy()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_run_stopped_in_the_middle_and_started_again_on_a_peer_ends_with_an_exact_copy));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        a.Peers.Add(b);
        await a.PutAsync("one", Payload);
        await a.PutAsync("two", Payload);
        await a.WriteFsDirectlyAsync("left-over", Payload);
        var id = await a.StartSwitchAsync("fs");
        using var stop = new CancellationTokenSource();
        a.Hold.ArmReads();
        var stopped = a.Engine.RunAsync(id, stop.Token);
        await a.Hold.Entered.WaitAsync(Limit);
        await stop.CancelAsync();
        a.Hold.Release();
        await ((Func<Task>)(() => stopped)).Should().ThrowAsync<OperationCanceledException>();
        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Copying, "a stop leaves the switch open for the next run");

        await b.Engine.RunAsync(id, CancellationToken.None).WaitAsync(Limit);

        (await b.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        (await b.Fs.EnumerateAsync().Select(entry => entry.Key).ToListAsync()).Should().BeEquivalentTo("one", "two");
    }

    [Fact]
    public async Task An_abort_during_the_copy_stops_it_and_writes_work_again()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_abort_during_the_copy_stops_it_and_writes_work_again));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.PutAsync("before", Payload);
        var id = await a.StartSwitchAsync("fs");
        a.Hold.ArmReads();
        var run = a.Engine.RunAsync(id, CancellationToken.None);
        await a.Hold.Entered.WaitAsync(Limit);

        await a.AbortAsync();
        await a.PutAsync("during", Payload);
        a.Hold.Release();
        await run.WaitAsync(Limit);

        var row = await a.RowAsync(id);
        row.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        row.Error.Should().Be("Stopped by a person.");
        (await a.GetBackendStateAsync()).ActiveBackend.Should().Be("db");
        (await a.GetAsync("during")).Should().Equal(Payload);
    }

    [Fact]
    public async Task The_first_access_of_a_new_replica_goes_to_the_stored_active_backend()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_first_access_of_a_new_replica_goes_to_the_stored_active_backend));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Done, activeBackendAfter: "fs");
        await using var late = ObjectStorageReplica.Build(db, _fsRoot);

        await late.PutAsync("first", Payload);

        (await a.Fs.GetMetadataAsync(Namespace, "first", CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_row_left_open_by_the_former_statuses_blocks_neither_writes_nor_a_new_switch()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_row_left_open_by_the_former_statuses_blocks_neither_writes_nor_a_new_switch));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.InsertMigrationAsync("resnapshotting");

        await a.PutAsync("written", Payload);
        var id = await a.StartSwitchAsync("fs");

        (await a.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Pending);
    }

    [Fact]
    public async Task A_switch_and_a_purge_are_refused_while_another_storage_change_holds_the_lock()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_switch_and_a_purge_are_refused_while_another_storage_change_holds_the_lock));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await a.InsertMigrationAsync(ObjectStorageMigrationStatus.Done, activeBackendAfter: "fs");
        using var scope = a.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        (await ObjectStorageAuthority.TryTakeMigrationMutexAsync(holder, CancellationToken.None)).Should().BeTrue();

        (await a.Awaiting(r => r.PurgeAsync()).Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be("storage_busy");
        (await a.Awaiting(r => r.StartSwitchAsync("db")).Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be("storage_busy");
    }

    [Fact]
    public async Task A_replica_that_missed_the_end_of_a_switch_still_starts_the_next_one_from_the_active_backend()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_replica_that_missed_the_end_of_a_switch_still_starts_the_next_one_from_the_active_backend));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        b.States.Get().ActiveBackend.Should().Be("db");
        await a.Engine.RunAsync(await a.StartSwitchAsync("fs"), CancellationToken.None);

        (await b.GetBackendStateAsync()).ActiveBackend.Should().Be("fs");

        (await b.RowAsync(await b.StartSwitchAsync("db"))).SourceBackend.Should().Be("fs");
    }

    [Fact]
    public async Task The_owner_of_the_job_runs_a_switch_that_was_started_on_another_replica()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_owner_of_the_job_runs_a_switch_that_was_started_on_another_replica));
        await using var owner = ObjectStorageReplica.Build(db, _fsRoot);
        await using var other = ObjectStorageReplica.Build(db, _fsRoot);
        await other.PutAsync("before", Payload);
        using var stop = new CancellationTokenSource();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Time.DuringWait = () =>
        {
            announced.TrySetResult();
            return Task.CompletedTask;
        };
        var tenure = owner.Services.GetRequiredService<ObjectStorageMigrationJob>().RunAsync(new TestOwnedContext(), stop.Token);

        await other.StartSwitchAsync("fs");
        await owner.Bus.DeliverAsync(ClusterChannels.ObjectStorageStateChanged, new ClusterSignal());

        await announced.Task.WaitAsync(Limit);
        await stop.CancelAsync();
        await ((Func<Task>)(() => tenure)).Should().ThrowAsync<OperationCanceledException>();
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
}

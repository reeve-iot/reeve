using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageFencedWritesTests
{
    private const int ObjectCount = 5;

    private const int ReEntryBegin = 1;
    private const int DeleteBegin = 2;
    private const int SecondBatchBegin = 4;
    private const int TotalsBegin = 6;
    private const int CopyingStatusBegin = 7;
    private const int FirstFlushBegin = 8;
    private const int SecondFlushBegin = 9;

    private static bool AtSecondBatch(World.Snapshot s) => s.Migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress && s.Rows == 2;

    private static bool AtTotals(World.Snapshot s) => s.Migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress && s.Rows == ObjectCount && s.Migration.TotalObjects is null;

    private static bool AtCopyingStatus(World.Snapshot s) => s.Migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress && s.Rows == ObjectCount && s.Migration.TotalObjects == ObjectCount;

    private static bool AtFirstFlush(World.Snapshot s) => s.Migration.Status == ObjectStorageMigrationStatus.Copying && s.Copied == 0 && s.Migration.CopiedObjects == 0;

    private static bool AtSecondFlush(World.Snapshot s) => s.Migration.Status == ObjectStorageMigrationStatus.Copying && s.Copied == 2 && s.Migration.CopiedObjects == 2;

    [Fact]
    public async Task A_former_owners_snapshot_batch_after_a_takeover_is_refused_and_the_new_owner_completes()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owners_snapshot_batch_after_a_takeover_is_refused_and_the_new_owner_completes));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.TakeOverBefore(SecondBatchBegin, "the second snapshot batch", AtSecondBatch);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Rows.Should().Be(2, "only the first batch committed; the refused one wrote nothing");
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.ResnapshotInProgress);
        stranded.Migration.Error.Should().BeNull("a refusal is not a failure");

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owners_snapshot_totals_after_a_takeover_are_refused_and_the_new_owner_completes()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owners_snapshot_totals_after_a_takeover_are_refused_and_the_new_owner_completes));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.TakeOverBefore(TotalsBegin, "the snapshot totals", AtTotals);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Rows.Should().Be(ObjectCount);
        stranded.Migration.TotalObjects.Should().BeNull("the refused totals wrote nothing");
        stranded.Migration.Error.Should().BeNull();

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owners_status_save_after_a_takeover_is_refused()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owners_status_save_after_a_takeover_is_refused));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.TakeOverBefore(CopyingStatusBegin, "the status save to copying", AtCopyingStatus);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.ResnapshotInProgress, "the save to copying was refused");
        stranded.Migration.Error.Should().BeNull();
        stranded.Rows.Should().Be(ObjectCount, "the snapshot itself finished before the takeover");

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owners_first_copy_flush_after_a_takeover_moves_neither_flags_nor_counter()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owners_first_copy_flush_after_a_takeover_moves_neither_flags_nor_counter));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.TakeOverBefore(FirstFlushBegin, "the first copy flush", AtFirstFlush);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Copying);
        stranded.Migration.CopiedObjects.Should().Be(0, "the refused flush moved neither the flags nor the counter");
        stranded.Copied.Should().Be(0);

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_resume_after_a_committed_copy_flush_counts_each_object_once()
    {
        await using var world = await World.CreateAsync(nameof(A_resume_after_a_committed_copy_flush_counts_each_object_once));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.TakeOverBefore(SecondFlushBegin, "the second copy flush", AtSecondFlush);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.CopiedObjects.Should().Be(2, "the first flush committed its counter");
        stranded.Copied.Should().Be(2, "and its flags, in the same transaction");

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owners_snapshot_delete_after_a_takeover_is_refused_and_the_new_owners_rows_survive()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owners_snapshot_delete_after_a_takeover_is_refused_and_the_new_owners_rows_survive));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        ObjectStorageMigrationRunOutcome? newOwnersOutcome = null;
        world.AfterCommitOf(
            ReEntryBegin,
            "the re-entry",
            s => s.Migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress && s.Rows == 0,
            async () =>
            {
                var b = await world.Tenures.TakeOverAsync("replica-b");
                newOwnersOutcome = await world.Engine.RunAsync(world.MigrationId, b, CancellationToken.None);
            });

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        newOwnersOutcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        world.AssertHooksMatched();
        var after = await world.ReadAsync();
        after.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        after.Rows.Should().Be(ObjectCount, "the former owner's delete was refused, so it did not remove the new owner's snapshot");
        after.Copied.Should().Be(ObjectCount);
        after.Migration.CopiedObjects.Should().Be(ObjectCount);
    }

    [Fact]
    public async Task A_resumed_snapshot_deletes_the_previous_one_in_bounded_fenced_chunks()
    {
        await using var world = await World.CreateAsync(nameof(A_resumed_snapshot_deletes_the_previous_one_in_bounded_fenced_chunks), ObjectStorageMigrationStatus.Snapshotting);
        await world.SeedSnapshotRowsAsync("previous", 5);
        world.Engine.SnapshotDeleteChunkSize = 2;
        var a = await world.Tenures.TakeOverAsync("replica-a");
        var rowCounts = new List<int>();
        world.Fence.AfterCommit = async _ => rowCounts.Add((await world.ReadAsync()).Rows);

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        var done = await world.ReadAsync();
        done.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        done.Rows.Should().Be(ObjectCount, "the previous snapshot's rows are gone and only the new snapshot remains");
        var largestStep = rowCounts.Zip(rowCounts.Skip(1), (before, after) => Math.Abs(after - before)).Max();
        largestStep.Should().BeLessThanOrEqualTo(2, "no fenced transaction deletes or inserts more than a chunk of rows");
        rowCounts.Should().Contain(0, "the delete ran to the end before the first insert");
    }

    [Fact]
    public async Task A_copy_flush_never_covers_more_than_the_flush_size_when_objects_vanished_from_the_source()
    {
        await using var world = await World.CreateAsync(nameof(A_copy_flush_never_covers_more_than_the_flush_size_when_objects_vanished_from_the_source));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        var copiedAfterEachFlush = new List<int>();
        world.Fence.AfterCommit = async n =>
        {
            if (n == CopyingStatusBegin)
            {
                var s = await world.ReadAsync();
                world.Check(CopyingStatusBegin, "the copying status save", s.Migration.Status == ObjectStorageMigrationStatus.Copying && s.Copied == 0, s);
                for (var i = 0; i < 3; i++)
                {
                    await world.Backend.DeleteAsync("test-plugin", $"k{i}", CancellationToken.None);
                }
            }
            else if (n > CopyingStatusBegin)
            {
                copiedAfterEachFlush.Add((await world.ReadAsync()).Copied);
            }
        };

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed, "the verify step then fails the migration on the missing objects");
        world.AssertHooksMatched();
        var after = await world.ReadAsync();
        after.Copied.Should().Be(ObjectCount, "a vanished object is flagged copied, so it is not looped on");
        after.Migration.CopiedObjects.Should().Be(2, "and it is not counted");
        var copiedSteps = copiedAfterEachFlush.Prepend(0).ToList();
        var largestFlush = copiedSteps.Zip(copiedSteps.Skip(1), (before, now) => now - before).Max();
        largestFlush.Should().BeLessThanOrEqualTo(2, "a flush covers at most the flush size however many of its objects vanished");
    }

    [Fact]
    public async Task A_tenure_that_stops_after_the_re_entry_writes_nothing_more_and_the_new_owner_completes()
    {
        await using var world = await World.CreateAsync(nameof(A_tenure_that_stops_after_the_re_entry_writes_nothing_more_and_the_new_owner_completes));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.Fence.BeforeBegin = async n =>
        {
            if (n == DeleteBegin)
            {
                var s = await world.ReadAsync();
                world.Check(DeleteBegin, "the snapshot delete", s.Migration.Status == ObjectStorageMigrationStatus.ResnapshotInProgress && s.Rows == 0, s);
                a.Stop();
            }
        };

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.ResnapshotInProgress, "the re-entry committed before the stop");
        stranded.Migration.Error.Should().BeNull();
        stranded.Rows.Should().Be(0);

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owner_that_claimed_a_pending_row_is_refused_at_its_re_entry()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owner_that_claimed_a_pending_row_is_refused_at_its_re_entry));
        var a = await world.Tenures.TakeOverAsync("replica-a");
        await world.Tenures.TakeOverAsync("replica-b");

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Snapshotting, "the claim is an unfenced compare-and-set, and its winner is refused from the re-entry on");
        stranded.Rows.Should().Be(0);
        stranded.Migration.Error.Should().BeNull();

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_former_owner_resuming_a_resnapshotting_row_is_refused_at_its_re_latch()
    {
        await using var world = await World.CreateAsync(nameof(A_former_owner_resuming_a_resnapshotting_row_is_refused_at_its_re_latch), ObjectStorageMigrationStatus.ResnapshotInProgress);
        var a = await world.Tenures.TakeOverAsync("replica-a");
        await world.Tenures.TakeOverAsync("replica-b");

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        var stranded = await world.ReadAsync();
        stranded.Migration.Status.Should().Be(ObjectStorageMigrationStatus.ResnapshotInProgress, "the refused re-latch left the row where the crash left it");
        stranded.Migration.Error.Should().BeNull();

        await world.AssertNewOwnerCompletesAsync();
    }

    [Fact]
    public async Task A_stale_cutover_of_a_migration_that_moved_on_is_refused_by_its_compare_and_set()
    {
        await using var world = await World.CreateAsync(nameof(A_stale_cutover_of_a_migration_that_moved_on_is_refused_by_its_compare_and_set), ObjectStorageMigrationStatus.Cutover);
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.Engine.DrainForTests = async (_, _) =>
        {
            await world.Peer("UPDATE core.object_storage_migration SET status = 'failed', error = 'peer' WHERE id = {0}", world.MigrationId);
            return true;
        };

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        var after = await world.ReadAsync();
        after.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Failed, "the stale cutover did not turn the peer's failure into done");
        after.Migration.Error.Should().Be("peer");
        after.ActiveBackendWritten.Should().BeFalse("the compare-and-set runs before the flip, and its refusal rolls the flip back");
    }

    [Fact]
    public async Task A_failure_write_never_overwrites_a_finished_migration()
    {
        await using var world = await World.CreateAsync(nameof(A_failure_write_never_overwrites_a_finished_migration), ObjectStorageMigrationStatus.Verifying);
        await world.SeedSnapshotRowsAsync("ghost", 1);
        var a = await world.Tenures.TakeOverAsync("replica-a");
        world.Fence.BeforeBegin = async n =>
        {
            var s = await world.ReadAsync();
            world.Check(n, "the failure write", n == 1 && s.Migration.Status == ObjectStorageMigrationStatus.Verifying, s);
            await world.Peer("UPDATE core.object_storage_migration SET status = 'done' WHERE id = {0}", world.MigrationId);
        };

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        world.AssertHooksMatched();
        var after = await world.ReadAsync();
        after.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Done, "a late failure does not overwrite a finished migration");
        after.Migration.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_migration_completes_under_the_fence_and_no_fenced_transaction_runs_past_five_seconds()
    {
        await using var world = await World.CreateAsync(nameof(A_migration_completes_under_the_fence_and_no_fenced_transaction_runs_past_five_seconds));
        var a = await world.Tenures.TakeOverAsync("replica-a");

        var outcome = await world.Engine.RunAsync(world.MigrationId, a, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        var done = await world.ReadAsync();
        done.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        done.Migration.CopiedObjects.Should().Be(ObjectCount);
        world.Fence.Durations.Should().NotBeEmpty().And.OnlyContain(d => d < TimeSpan.FromSeconds(5));
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly string databaseName;

        private readonly List<string> misfires = [];

        private World(ServiceProvider provider, ReeveDbContext db, DatabaseObjectStorageBackend backend, string databaseName, TenureDatabase tenures, DatabaseMigrationFence fence, Guid migrationId)
        {
            this.provider = provider;
            Db = db;
            Backend = backend;
            this.databaseName = databaseName;
            Tenures = tenures;
            Fence = fence;
            MigrationId = migrationId;
            Engine = provider.GetRequiredService<ObjectStorageMigrationEngine>();
        }

        public sealed record Snapshot(ObjectStorageMigrationEntity Migration, int Rows, int Copied, bool ActiveBackendWritten);

        public ReeveDbContext Db { get; }

        public DatabaseObjectStorageBackend Backend { get; }

        public TenureDatabase Tenures { get; }

        public DatabaseMigrationFence Fence { get; }

        public Guid MigrationId { get; }

        public ObjectStorageMigrationEngine Engine { get; }

        public static async Task<World> CreateAsync(string name, string status = ObjectStorageMigrationStatus.Pending)
        {
            var db = await TestDbContextFactory.CreateAsync(name);
            var connectionString = db.Database.GetConnectionString()!;
            var tenures = await TenureDatabase.CreateAsync(connectionString);

            var dataProtection = new EphemeralDataProtectionProvider();
            var backend = new DatabaseObjectStorageBackend(db, new ObjectStorageEncryptor(dataProtection), BackendCapReader.CreateForTests());
            for (var i = 0; i < ObjectCount; i++)
            {
                await using var payload = new MemoryStream(Encoding.UTF8.GetBytes($"payload-{i}"), writable: false);
                await backend.WriteAsync("test-plugin", $"k{i}", payload, payload.Length, sensitive: false, CancellationToken.None);
            }

            var fence = new DatabaseMigrationFence();
            var services = new ServiceCollection();
            services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString));
            services.AddSingleton<IDataProtectionProvider>(dataProtection);
            services.AddSingleton<ObjectStorageEncryptor>();
            services.AddSingleton<BackendCapReader>(_ => BackendCapReader.CreateForTests());
            services.AddSingleton<RuntimeSettingsEncryptor>();
            services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
            services.AddKnownSecretRegistry();
            services.AddScoped<DatabaseObjectStorageBackend>();
            services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());
            services.AddSingleton<MigrationStatusCache>();
            services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
                sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db" }));
            services.AddSingleton<IObjectStorageBackendCapProvider>(new DefaultObjectStorageBackendCapProvider(new[] { "db" }));
            services.AddLogging();
            services.AddSingleton<IMigrationFence>(fence);
            services.AddSingleton<ObjectStorageMigrationEngine>();
            var provider = services.BuildServiceProvider();
            var engine = provider.GetRequiredService<ObjectStorageMigrationEngine>();
            engine.SnapshotBatchSize = 2;
            engine.CopyFlushSize = 2;

            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "db",
                TargetConfig = "{}",
                Status = status,
                TotalObjects = status == ObjectStorageMigrationStatus.Pending ? null : ObjectCount,
                CopiedObjects = status == ObjectStorageMigrationStatus.Pending ? 0 : ObjectCount,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            return new World(provider, db, backend, name, tenures, fence, id);
        }

        public async Task<Snapshot> ReadAsync()
        {
            await using var fresh = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(Db.Database.GetConnectionString()!).Options);
            var migration = await fresh.ObjectStorageMigrations.AsNoTracking().SingleAsync(m => m.Id == MigrationId);
            var rows = await fresh.ObjectStorageMigrationObjects.CountAsync(o => o.MigrationId == MigrationId);
            var copied = await fresh.ObjectStorageMigrationObjects.CountAsync(o => o.MigrationId == MigrationId && o.Copied);
            var written = await fresh.RuntimeSettings.AnyAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                                                   && r.Key == MigrationStatusCache.ActiveBackendKey);
            return new Snapshot(migration, rows, copied, written);
        }

        public async Task Peer(string sql, params object[] parameters)
        {
            await using var fresh = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(Db.Database.GetConnectionString()!).Options);
            await fresh.Database.ExecuteSqlRawAsync(sql, parameters);
        }

        public void Check(int number, string stands, bool matches, Snapshot state)
        {
            if (!matches)
            {
                misfires.Add($"fenced begin {number} no longer stands for {stands}: status {state.Migration.Status}, rows {state.Rows}, copied {state.Copied}, counter {state.Migration.CopiedObjects}, total {state.Migration.TotalObjects}");
            }
        }

        public void AssertHooksMatched() => misfires.Should().BeEmpty("a renumbered fenced write must fail the test, not retarget it");

        public void TakeOverBefore(int number, string stands, Func<Snapshot, bool> state)
        {
            Fence.BeforeBegin = async n =>
            {
                if (n == number)
                {
                    var now = await ReadAsync();
                    Check(number, stands, state(now), now);
                    await Tenures.TakeOverAsync("replica-b");
                }
            };
        }

        public void AfterCommitOf(int number, string stands, Func<Snapshot, bool> state, Func<Task> act)
        {
            Fence.AfterCommit = async n =>
            {
                if (n == number)
                {
                    var now = await ReadAsync();
                    Check(number, stands, state(now), now);
                    await act();
                }
            };
        }

        public async Task SeedSnapshotRowsAsync(string ns, int count)
        {
            for (var i = 0; i < count; i++)
            {
                Db.ObjectStorageMigrationObjects.Add(new ObjectStorageMigrationObjectEntity
                {
                    MigrationId = MigrationId,
                    Namespace = ns,
                    Key = $"s{i}",
                    Size = 1,
                });
            }

            await Db.SaveChangesAsync();
        }

        public async Task AssertNewOwnerCompletesAsync()
        {
            AssertHooksMatched();
            Fence.BeforeBegin = null;
            Fence.AfterCommit = null;
            var b = await Tenures.TakeOverAsync("replica-resumer");

            var outcome = await Engine.RunAsync(MigrationId, b, CancellationToken.None);

            outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
            var done = await ReadAsync();
            done.Migration.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            done.Migration.Error.Should().BeNull();
            done.Migration.TotalObjects.Should().Be(ObjectCount);
            done.Migration.CopiedObjects.Should().Be(ObjectCount, "the new owner's snapshot started from its own delete, so nothing is counted twice");
            done.Rows.Should().Be(ObjectCount);
            done.Copied.Should().Be(ObjectCount, "every object ends flagged copied exactly once");
            Fence.Durations.Should().NotBeEmpty().And.OnlyContain(d => d < TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}

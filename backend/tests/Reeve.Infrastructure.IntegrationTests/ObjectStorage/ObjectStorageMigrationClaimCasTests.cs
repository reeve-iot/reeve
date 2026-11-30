using System.Text;
using System.Threading;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageMigrationClaimCasTests
{
    private static int _copyWrites;
    private static int _verifyReads;

    private static int _sourceEnumerations;

    private static (ServiceProvider Sp, ObjectStorageMigrationEngine Engine, MigrationStatusCache Cache)
        BuildHarness(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        var connectionString = db.Database.GetConnectionString()!;
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString));

        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton<BackendCapReader>(_ => BackendCapReader.CreateForTests());
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();
        services.AddScoped<DatabaseObjectStorageBackend>();

        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) =>
            new CallCountingBackend(sp.GetRequiredService<DatabaseObjectStorageBackend>(), name: "db"));
        services.AddKeyedScoped<IObjectStorageBackend>("spy", (sp, _) =>
            new CallCountingBackend(sp.GetRequiredService<DatabaseObjectStorageBackend>(), name: "spy"));

        services.AddSingleton<MigrationStatusCache>();
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
            sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db", "spy" }));
        services.AddSingleton<IObjectStorageBackendCapProvider>(new DefaultObjectStorageBackendCapProvider(new[] { "db", "spy" }));
        services.AddLogging();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();

        var sp = services.BuildServiceProvider();
        return (sp, sp.GetRequiredService<ObjectStorageMigrationEngine>(), sp.GetRequiredService<MigrationStatusCache>());
    }

    private static async Task SeedSourceAsync(ReeveDbContext db, params (string Ns, string Key, byte[] Payload)[] objects)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        var backend = new DatabaseObjectStorageBackend(db, encryptor, BackendCapReader.CreateForTests());
        foreach (var (ns, key, payload) in objects)
        {
            await using var src = new MemoryStream(payload, writable: false);
            await backend.WriteAsync(ns, key, src, payload.Length, sensitive: false, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Resume_after_crash_during_snapshot_reruns_snapshot()
    {
        Interlocked.Exchange(ref _copyWrites, 0);
        Interlocked.Exchange(ref _verifyReads, 0);

        using var db = await TestDbContextFactory.CreateAsync(nameof(Resume_after_crash_during_snapshot_reruns_snapshot));
        await SeedSourceAsync(db,
            ("p", "a", Encoding.UTF8.GetBytes("aaa")),
            ("p", "b", Encoding.UTF8.GetBytes("bbbb")));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "spy",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Snapshotting,
            TotalObjects = 1,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        db.ObjectStorageMigrationObjects.AddRange(
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "p", Key = "a", Size = 0, Copied = true },
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "ghost", Key = "gone", Size = 0, Copied = true });
        await db.SaveChangesAsync();

        var (sp, engine, cache) = BuildHarness(db);
        await using (sp)
        {
            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Resume_after_crash_during_snapshot_reruns_snapshot), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(2);
            final.CopiedObjects.Should().Be(2);
            final.Error.Should().BeNull();

            var snapKeys = await verify.ObjectStorageMigrationObjects.AsNoTracking()
                .Where(o => o.MigrationId == id)
                .Select(o => new { o.Namespace, o.Key, o.Size, o.Copied })
                .ToListAsync();
            snapKeys.Should().HaveCount(2);
            snapKeys.Should().NotBeEmpty().And.OnlyContain(o => o.Copied);
            snapKeys.Should().NotContain(o => o.Namespace == "ghost");
            snapKeys.Should().Contain(o => o.Namespace == "p" && o.Key == "a");
            snapKeys.Should().Contain(o => o.Namespace == "p" && o.Key == "b");

            snapKeys.Should().NotBeEmpty().And.OnlyContain(o => o.Size > 0);
            snapKeys.Single(o => o.Key == "a").Size.Should().Be(3);
            snapKeys.Single(o => o.Key == "b").Size.Should().Be(4);

            Volatile.Read(ref _copyWrites).Should().BeGreaterThan(0, "the copy step must have written to the target before cutover");
            Volatile.Read(ref _verifyReads).Should().BeGreaterThan(0, "the verify step must have read the target before cutover");

            var setting = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                       && r.Key == MigrationStatusCache.ActiveBackendKey);
            setting.Should().NotBeNull();
            setting!.Value.Should().Contain("spy");
            cache.ActiveBackend.Should().Be("spy");
            cache.IsMigrationActive.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Losing_re_entry_cas_does_not_switch_active_backend()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Losing_re_entry_cas_does_not_switch_active_backend));
        await SeedSourceAsync(db, ("p", "a", Encoding.UTF8.GetBytes("x")));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "spy",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Done,
            TotalObjects = 1,
            CopiedObjects = 1,
            StartedUtc = DateTimeOffset.UtcNow,
            CompletedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (sp, engine, _) = BuildHarness(db);
        await using (sp)
        {
            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Losing_re_entry_cas_does_not_switch_active_backend), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);

            var setting = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                       && r.Key == MigrationStatusCache.ActiveBackendKey);
            setting.Should().BeNull();
        }
    }

    [Fact]
    public async Task Concurrent_runners_claim_pending_into_snapshotting_exactly_once()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Concurrent_runners_claim_pending_into_snapshotting_exactly_once));
        await SeedSourceAsync(db,
            ("p", "a", Encoding.UTF8.GetBytes("1")),
            ("p", "b", Encoding.UTF8.GetBytes("2")),
            ("p", "c", Encoding.UTF8.GetBytes("3")));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "spy",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Pending,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (spA, engineA, _) = BuildHarness(db);
        var (spB, engineB, _) = BuildHarness(db);
        await using (spA)
        await using (spB)
        {
            await Task.WhenAll(
                Task.Run(() => engineA.RunAsync(id, new TestOwnedContext(), CancellationToken.None)),
                Task.Run(() => engineB.RunAsync(id, new TestOwnedContext(), CancellationToken.None)));

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Concurrent_runners_claim_pending_into_snapshotting_exactly_once), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(3);
            final.CopiedObjects.Should().Be(3);
            final.Error.Should().BeNull();

            var snapshotCount = await verify.ObjectStorageMigrationObjects.AsNoTracking()
                .CountAsync(o => o.MigrationId == id);
            snapshotCount.Should().Be(3);
        }
    }

    [Fact]
    public async Task Concurrent_resumers_reenter_snapshotting_exactly_once()
    {
        Interlocked.Exchange(ref _copyWrites, 0);
        Interlocked.Exchange(ref _verifyReads, 0);
        Interlocked.Exchange(ref _sourceEnumerations, 0);

        using var db = await TestDbContextFactory.CreateAsync(nameof(Concurrent_resumers_reenter_snapshotting_exactly_once));
        await SeedSourceAsync(db,
            ("p", "a", Encoding.UTF8.GetBytes("1")),
            ("p", "b", Encoding.UTF8.GetBytes("22")),
            ("p", "c", Encoding.UTF8.GetBytes("333")));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "spy",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Snapshotting,
            TotalObjects = 1,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        db.ObjectStorageMigrationObjects.AddRange(
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "p", Key = "a", Copied = true },
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "ghost", Key = "gone", Copied = true });
        await db.SaveChangesAsync();

        var (spA, engineA, _) = BuildHarness(db);
        var (spB, engineB, _) = BuildHarness(db);
        await using (spA)
        await using (spB)
        {
            await Task.WhenAll(
                Task.Run(() => engineA.RunAsync(id, new TestOwnedContext(), CancellationToken.None)),
                Task.Run(() => engineB.RunAsync(id, new TestOwnedContext(), CancellationToken.None)));

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Concurrent_resumers_reenter_snapshotting_exactly_once), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            Volatile.Read(ref _sourceEnumerations).Should().Be(2,
                "exactly one runner may re-run the destructive snapshot; a self-assigning CAS lets both re-snapshot the source");

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done,
                "the single-winner re-entry latch must let exactly one runner re-snapshot and cut over cleanly");
            final.Error.Should().BeNull("a double-driven re-snapshot raises a PK unique-violation");
            final.TotalObjects.Should().Be(3, "the re-snapshot rebuilt the table from the 3 source objects");
            final.CopiedObjects.Should().Be(3);

            var snap = await verify.ObjectStorageMigrationObjects.AsNoTracking()
                .Where(o => o.MigrationId == id)
                .Select(o => new { o.Namespace, o.Key, o.Copied })
                .ToListAsync();
            snap.Should().HaveCount(3);
            snap.Should().NotContain(o => o.Namespace == "ghost");
            snap.Should().NotBeEmpty().And.OnlyContain(o => o.Copied);

            var setting = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                       && r.Key == MigrationStatusCache.ActiveBackendKey);
            setting.Should().NotBeNull();
            setting!.Value.Should().Contain("spy");
        }
    }

    private sealed class CallCountingBackend : IObjectStorageBackend
    {
        private readonly IObjectStorageBackend _inner;

        public CallCountingBackend(IObjectStorageBackend inner, string name)
        {
            _inner = inner;
            Name = name;
        }

        public string Name { get; }
        public long MaxObjectSizeBytes => _inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
        {
            Interlocked.Increment(ref _verifyReads);
            return _inner.GetMetadataAsync(ns, key, ct);
        }

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
            => _inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            Interlocked.Increment(ref _copyWrites);
            return _inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
            => _inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default)
        {
            if (Name == "db")
            {
                Interlocked.Increment(ref _sourceEnumerations);
            }
            return _inner.EnumerateAsync(ns, ct);
        }
    }
}

using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class CrossBackendMigrationTests : IDisposable
{
    private readonly string _fsRoot;

    public CrossBackendMigrationTests()
    {
        _fsRoot = Path.Combine(Path.GetTempPath(), "fs-migration-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fsRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_fsRoot))
            {
                Directory.Delete(_fsRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private (ServiceProvider Sp, ObjectStorageMigrationEngine Engine, MigrationStatusCache Cache, FilesystemObjectStorageBackend Fs)
        BuildHarness(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        var connectionString = db.Database.GetConnectionString()!;
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString));

        services.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton<BackendCapReader>(_ => BackendCapReader.CreateForTests());
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();

        services.AddScoped<DatabaseObjectStorageBackend>();
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());

        services.AddSingleton<FilesystemBackendConfigReader>(_ => new FilesystemBackendConfigReader(_fsRoot));
        services.AddSingleton<FilesystemObjectStorageBackend>(sp => new FilesystemObjectStorageBackend(
            sp.GetRequiredService<FilesystemBackendConfigReader>(),
            sp.GetRequiredService<ObjectStorageEncryptor>(),
            sp.GetRequiredService<BackendCapReader>(),
            NullLogger<FilesystemObjectStorageBackend>.Instance));
        services.AddKeyedSingleton<IObjectStorageBackend>("fs", (sp, _) => sp.GetRequiredService<FilesystemObjectStorageBackend>());

        services.AddSingleton<MigrationStatusCache>();
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
            sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db", "fs" }));
        services.AddSingleton<IObjectStorageBackendCapProvider>(sp =>
            new RegisteredBackendCapProvider(sp.GetRequiredService<BackendCapReader>(), new[] { "db", "fs" }));

        services.AddLogging();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();

        var sp2 = services.BuildServiceProvider();
        var engine = sp2.GetRequiredService<ObjectStorageMigrationEngine>();
        var cache = sp2.GetRequiredService<MigrationStatusCache>();
        var fs = sp2.GetRequiredService<FilesystemObjectStorageBackend>();
        return (sp2, engine, cache, fs);
    }

    private static async Task SeedDbSourceAsync(ReeveDbContext db, params (string Ns, string Key, byte[] Payload, bool Sensitive)[] objects)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        var capReader = BackendCapReader.CreateForTests();
        var backend = new DatabaseObjectStorageBackend(db, encryptor, capReader);
        foreach (var (ns, key, payload, sensitive) in objects)
        {
            await using var src = new MemoryStream(payload, writable: false);
            await backend.WriteAsync(ns, key, src, payload.Length, sensitive, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DB_to_FS_migration_preserves_sensitive_flag_round_trip_decrypts()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(DB_to_FS_migration_preserves_sensitive_flag_round_trip_decrypts));

        var plainPayload = Encoding.UTF8.GetBytes("plain-content");
        var sensitivePayload = Encoding.UTF8.GetBytes("super-secret-fabric-key");
        await SeedDbSourceAsync(db,
            ("matter-plugin", "config", plainPayload, false),
            ("matter-plugin", "fabric/abc", sensitivePayload, true));

        var (sp, engine, cache, fs) = BuildHarness(db);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "fs",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(DB_to_FS_migration_preserves_sensitive_flag_round_trip_decrypts), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(2);
            final.CopiedObjects.Should().Be(2);
            final.Error.Should().BeNull();

            var snapshotRows = await verify.ObjectStorageMigrationObjects
                .AsNoTracking()
                .Where(o => o.MigrationId == id)
                .ToListAsync();
            snapshotRows.Should().HaveCount(2);
            snapshotRows.Single(r => r.Key == "config").Sensitive.Should().BeFalse();
            snapshotRows.Single(r => r.Key == "fabric/abc").Sensitive.Should().BeTrue();

            cache.ActiveBackend.Should().Be("fs");

            await using var plainRead = await fs.OpenReadAsync("matter-plugin", "config", CancellationToken.None);
            plainRead.Should().NotBeNull();
            using var plainMs = new MemoryStream();
            await plainRead!.CopyToAsync(plainMs);
            plainMs.ToArray().Should().Equal(plainPayload);

            await using var sensRead = await fs.OpenReadAsync("matter-plugin", "fabric/abc", CancellationToken.None);
            sensRead.Should().NotBeNull();
            using var sensMs = new MemoryStream();
            await sensRead!.CopyToAsync(sensMs);
            sensMs.ToArray().Should().Equal(sensitivePayload);

            var (sensitivePayloadPath, _) = fs.BuildPaths("matter-plugin", "fabric/abc");
            File.Exists(sensitivePayloadPath).Should().BeTrue();
            var onDiskSensitive = await File.ReadAllBytesAsync(sensitivePayloadPath);
            onDiskSensitive.Should().NotEqual(sensitivePayload, "sensitive payload must not land on disk as plaintext");
            onDiskSensitive.Length.Should().BeGreaterThan(sensitivePayload.Length);

            var (plainPayloadPath, _) = fs.BuildPaths("matter-plugin", "config");
            File.Exists(plainPayloadPath).Should().BeTrue();
            (await File.ReadAllBytesAsync(plainPayloadPath)).Should().Equal(plainPayload);
        }
    }

    [Fact]
    public async Task A_target_left_with_objects_by_an_earlier_migration_mirrors_the_source_at_cutover()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_target_left_with_objects_by_an_earlier_migration_mirrors_the_source_at_cutover));
        await SeedDbSourceAsync(db, ("widgets", "kept", Encoding.UTF8.GetBytes("current"), false));

        var (sp, engine, cache, fs) = BuildHarness(db);
        await using (sp)
        {
            foreach (var (key, payload) in new[] { ("kept", "stale copy"), ("deleted-since", "should not come back") })
            {
                await using var stale = new MemoryStream(Encoding.UTF8.GetBytes(payload), writable: false);
                await fs.WriteAsync("widgets", key, stale, stale.Length, sensitive: false, CancellationToken.None);
            }

            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "fs",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            cache.ActiveBackend.Should().Be("fs");
            (await fs.GetMetadataAsync("widgets", "deleted-since", CancellationToken.None)).Should().BeNull();
            await using var kept = await fs.OpenReadAsync("widgets", "kept", CancellationToken.None);
            using var reader = new StreamReader(kept!);
            (await reader.ReadToEndAsync()).Should().Be("current");
        }
    }

    [Fact]
    public async Task DB_to_FS_migration_with_no_objects_completes()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(DB_to_FS_migration_with_no_objects_completes));

        var (sp, engine, cache, _) = BuildHarness(db);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "fs",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(nameof(DB_to_FS_migration_with_no_objects_completes), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(0);
            cache.ActiveBackend.Should().Be("fs");
        }
    }

    [Fact]
    public void BackendCapReader_rethrows_on_infra_error()
    {
        var missingDb = "infra_cap_test_" + Guid.NewGuid().ToString("n");
        var badConnectionString =
            $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={missingDb};Username=reeve;Password=reeve;Pooling=false;Command Timeout=5";

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(badConnectionString));
        using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var reader = new BackendCapReader(scopeFactory, NullLogger<BackendCapReader>.Instance);

        var act = () => reader.GetCap("s3");
        act.Should().Throw<Exception>(
            "an unreachable DB is an infra error and must surface, not be swallowed into a cached default");

        var actAgain = () => reader.GetCap("s3");
        actAgain.Should().Throw<Exception>(
            "an infra error must not cache the default caps (the snapshot stays cold for the next retry)");
    }
}

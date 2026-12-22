using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class MigrationEngineIntegrationTests
{
    private static (ServiceProvider Sp, ReeveDbContext Db, ObjectStorageMigrationEngine Engine, MigrationStatusCache Cache, IObjectStorageBackendCapProvider CapProvider)
        BuildHarness(
            ReeveDbContext db,
            IObjectStorageBackendCapProvider? capProvider = null,
            IReadOnlyList<ObjectStorageProviderDefinition>? providers = null,
            IReadOnlyDictionary<string, IObjectStorageBackend>? backends = null)
    {
        capProvider ??= new DefaultObjectStorageBackendCapProvider(new[] { "db" });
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
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());

        services.AddSingleton<MigrationStatusCache>();
        if (backends is not null)
        {
            services.AddScoped<IObjectStorageBackendResolver>(_ => new MapBackendResolver(backends));
        }
        else
        {
            services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
                sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db" }));
        }

        if (providers is not null)
        {
            var catalog = new ObjectStorageProviderCatalog(new SettableConfigView<ObjectStorageConfig>(), ManagedFeatureSet.None);
            catalog.Install(new ObjectStorageConfig([ObjectStorageProviderDefinition.BuiltInDatabase, .. providers]));
            services.AddSingleton(catalog);
        }

        services.AddSingleton(capProvider);
        services.AddLogging();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();

        var sp = services.BuildServiceProvider();
        var engine = sp.GetRequiredService<ObjectStorageMigrationEngine>();
        var cache = sp.GetRequiredService<MigrationStatusCache>();
        return (sp, db, engine, cache, capProvider);
    }

    private static async Task<DatabaseObjectStorageBackend> SeedSourceAsync(ReeveDbContext db, IDataProtectionProvider dpp, params (string Ns, string Key, byte[] Payload, bool Sensitive)[] objects)
    {
        var encryptor = new ObjectStorageEncryptor(dpp);
        var capReader = BackendCapReader.CreateForTests();
        var backend = new DatabaseObjectStorageBackend(db, encryptor, capReader);
        foreach (var (ns, key, payload, sensitive) in objects)
        {
            await using var src = new MemoryStream(payload, writable: false);
            await backend.WriteAsync(ns, key, src, payload.Length, sensitive: sensitive, CancellationToken.None);
        }
        return backend;
    }

    [Fact]
    public async Task No_op_self_migration_completes_through_cutover()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(No_op_self_migration_completes_through_cutover));
        await SeedSourceAsync(db, TestDbContextFactory.DataProtectionProvider,
            ("test-plugin", "k1", Encoding.UTF8.GetBytes("hello"), false),
            ("test-plugin", "k2", Encoding.UTF8.GetBytes("world"), false),
            ("other-plugin", "x", Encoding.UTF8.GetBytes("xx"), false));

        var (sp, _, engine, cache, _) = BuildHarness(db);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "db",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(nameof(No_op_self_migration_completes_through_cutover), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(3);
            final.CopiedObjects.Should().Be(3);
            final.Error.Should().BeNull();
            final.CompletedUtc.Should().NotBeNull();

            var setting = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                       && r.Key == MigrationStatusCache.ActiveBackendKey);
            setting.Should().NotBeNull();
            setting!.Value.Should().Contain("db");

            cache.ActiveBackend.Should().Be("db");
            cache.IsMigrationActive.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Cap_validation_refuses_when_any_object_exceeds_target_cap()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Cap_validation_refuses_when_any_object_exceeds_target_cap));

        await SeedSourceAsync(db, TestDbContextFactory.DataProtectionProvider,
            ("test-plugin", "big", new byte[] { 1, 2, 3, 4, 5 }, false));

        var capProvider = new StubCapProvider(name: "tiny", cap: 1L);

        var (sp, _, engine, _, _) = BuildHarness(db, capProvider);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "tiny",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Cap_validation_refuses_when_any_object_exceeds_target_cap), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
            final.Error.Should().NotBeNull();
            final.Error!.Should().Contain("exceeds");
            final.Error.Should().Contain("big");
        }
    }

    [Fact]
    public async Task Migration_is_resumable_after_engine_restart_with_no_objects_copied_yet()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Migration_is_resumable_after_engine_restart_with_no_objects_copied_yet));
        await SeedSourceAsync(db, TestDbContextFactory.DataProtectionProvider,
            ("p", "a", new byte[] { 1 }, false),
            ("p", "b", new byte[] { 2 }, false));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "db",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Copying,
            TotalObjects = 2,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        db.ObjectStorageMigrationObjects.AddRange(
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "p", Key = "a", Copied = false },
            new ObjectStorageMigrationObjectEntity { MigrationId = id, Namespace = "p", Key = "b", Copied = false });
        await db.SaveChangesAsync();

        var (sp2, _, engine2, _, _) = BuildHarness(db);
        await using (sp2)
        {
            await engine2.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Migration_is_resumable_after_engine_restart_with_no_objects_copied_yet), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.CopiedObjects.Should().Be(2);
        }
    }

    [Fact]
    public async Task Concurrent_runners_for_the_same_pending_migration_do_not_double_drive_it()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Concurrent_runners_for_the_same_pending_migration_do_not_double_drive_it));
        await SeedSourceAsync(db, TestDbContextFactory.DataProtectionProvider,
            ("p", "a", new byte[] { 1 }, false),
            ("p", "b", new byte[] { 2 }, false),
            ("p", "c", new byte[] { 3 }, false));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "db",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Pending,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (spA, _, engineA, _, _) = BuildHarness(db);
        var (spB, _, engineB, _, _) = BuildHarness(db);
        await using (spA)
        await using (spB)
        {
            await Task.WhenAll(
                Task.Run(() => engineA.RunAsync(id, new TestOwnedContext(), CancellationToken.None)),
                Task.Run(() => engineB.RunAsync(id, new TestOwnedContext(), CancellationToken.None)));

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Concurrent_runners_for_the_same_pending_migration_do_not_double_drive_it), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(3);
            final.CopiedObjects.Should().Be(3);
            final.Error.Should().BeNull();

            var snapshotCount = await verify.ObjectStorageMigrationObjects
                .AsNoTracking()
                .CountAsync(o => o.MigrationId == id);
            snapshotCount.Should().Be(3);
        }
    }

    private static ObjectStorageProviderDefinition Bucket(string name, string endpoint) => new()
    {
        Name = name, Kind = ObjectStorageProviderKind.S3, Bucket = "shared", Prefix = "p", Endpoint = endpoint,
        AccessKey = "ak", SecretKey = "sk", Region = "us-east-1",
    };

    private static async Task<ObjectStorageMigrationEntity> RunPendingMigrationAsync(
        ReeveDbContext db, string testName, ObjectStorageProviderDefinition source, ObjectStorageProviderDefinition target,
        IReadOnlyDictionary<string, IObjectStorageBackend> backends)
    {
        var (sp, _, engine, _, _) = BuildHarness(
            db, new DefaultObjectStorageBackendCapProvider(new[] { "db", source.Name, target.Name }), [source, target], backends);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = source.Name,
                TargetBackend = target.Name,
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
            return await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
        }
    }

    [Fact]
    public async Task A_migration_between_providers_sharing_a_location_fails_before_anything_is_copied()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_migration_between_providers_sharing_a_location_fails_before_anything_is_copied));
        var store = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        store[("plugin", "kept")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(store),
            ["new"] = new MapObjectStorageBackend(store),
        };

        var final = await RunPendingMigrationAsync(
            db, nameof(A_migration_between_providers_sharing_a_location_fails_before_anything_is_copied),
            Bucket("old", "http://minio:9000"), Bucket("new", "http://MINIO:9000/"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        final.Error.Should().Contain("share a storage location");
        final.CopiedObjects.Should().Be(0);
    }

    [Fact]
    public async Task A_migration_whose_target_reaches_the_source_under_another_spelling_fails_on_the_identity_probe()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_migration_whose_target_reaches_the_source_under_another_spelling_fails_on_the_identity_probe));
        var store = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        store[("plugin", "kept")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(store),
            ["new"] = new MapObjectStorageBackend(store),
        };

        var final = await RunPendingMigrationAsync(
            db, nameof(A_migration_whose_target_reaches_the_source_under_another_spelling_fails_on_the_identity_probe),
            Bucket("old", "http://minio:9000"), Bucket("new", "http://172.18.0.5:9000"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        final.Error.Should().Contain("storage_provider_same_storage");
        final.CopiedObjects.Should().Be(0);
        store.Keys.Should().Equal(("plugin", "kept"));
    }

    [Fact]
    public async Task A_migration_deletes_what_the_target_holds_outside_the_snapshot_before_it_cuts_over()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_migration_deletes_what_the_target_holds_outside_the_snapshot_before_it_cuts_over));
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        source[("plugin", "kept")] = [1];
        var target = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        target[("plugin", "left-by-an-earlier-attempt")] = [9];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(source),
            ["new"] = new MapObjectStorageBackend(target),
        };

        var final = await RunPendingMigrationAsync(
            db, nameof(A_migration_deletes_what_the_target_holds_outside_the_snapshot_before_it_cuts_over),
            Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        target.Keys.Should().Equal(("plugin", "kept"));
    }

    [Fact]
    public async Task An_abort_during_the_copy_ends_the_pass_and_the_migration_stays_failed_without_a_cutover()
    {
        const string testName = nameof(An_abort_during_the_copy_ends_the_pass_and_the_migration_stays_failed_without_a_cutover);
        using var db = await TestDbContextFactory.CreateAsync(testName);
        var id = Guid.NewGuid();
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        source[("plugin", "a")] = [1];
        source[("plugin", "b")] = [2];
        var target = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        var aborts = 0;
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(source)
            {
                BeforeRead = async (ns, _, _) =>
                {
                    if (ns == "plugin" && Interlocked.Increment(ref aborts) == 1)
                    {
                        using var admin = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
                        (await ObjectStorageMigrationAbort.MarkAbortedAsync(admin, id, DateTimeOffset.UtcNow, CancellationToken.None))
                            .Should().Be(1);
                    }
                },
            },
            ["new"] = new MapObjectStorageBackend(target),
        };

        var (sp, _, engine, _, _) = BuildHarness(
            db, new DefaultObjectStorageBackendCapProvider(new[] { "db", "old", "new" }),
            [Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000")], backends);
        await using (sp)
        {
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "old",
                TargetBackend = "new",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            var outcome = await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
            using var verify = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
            final.Error.Should().Be(ObjectStorageMigrationAbort.Error);
            final.CopiedObjects.Should().Be(0);
            var active = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                                       && r.Key == MigrationStatusCache.ActiveBackendKey);
            active?.Value.Should().NotContain("new");
            aborts.Should().Be(2, "the copy reads one more object before its progress flush finds the migration ended");
        }
    }

    [Fact]
    public async Task A_pass_stuck_in_a_storage_read_ends_when_the_migration_is_aborted()
    {
        const string testName = nameof(A_pass_stuck_in_a_storage_read_ends_when_the_migration_is_aborted);
        using var db = await TestDbContextFactory.CreateAsync(testName);
        var id = Guid.NewGuid();
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        source[("plugin", "a")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(source)
            {
                BeforeRead = async (ns, _, ct) =>
                {
                    if (ns != "plugin") return;
                    using (var admin = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false))
                    {
                        await ObjectStorageMigrationAbort.MarkAbortedAsync(admin, id, DateTimeOffset.UtcNow, CancellationToken.None);
                    }

                    await Task.Delay(Timeout.Infinite, ct);
                },
            },
            ["new"] = new MapObjectStorageBackend(new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>()),
        };

        var (sp, _, engine, _, _) = BuildHarness(
            db, new DefaultObjectStorageBackendCapProvider(new[] { "db", "old", "new" }),
            [Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000")], backends);
        await using (sp)
        {
            engine.AbortPollInterval = TimeSpan.FromMilliseconds(50);
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "old",
                TargetBackend = "new",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            var outcome = await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
            using var verify = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
            final.Error.Should().Be(ObjectStorageMigrationAbort.Error);
        }
    }

    private sealed class StubCapProvider : IObjectStorageBackendCapProvider
    {
        private readonly string _name;
        private readonly long _cap;
        public StubCapProvider(string name, long cap)
        {
            _name = name;
            _cap = cap;
        }
        public long? GetMaxObjectSizeBytes(string backendName) =>
            backendName == _name ? _cap : backendName == "db" ? 50L * 1024 * 1024 : null;
    }
}

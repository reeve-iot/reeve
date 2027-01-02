using System.Text;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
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
    private static (ServiceProvider Sp, ReeveDbContext Db, ObjectStorageMigrationEngine Engine, ObjectStorageStateCache Cache, IObjectStorageBackendCapProvider CapProvider)
        BuildHarness(
            ReeveDbContext db,
            IObjectStorageBackendCapProvider? capProvider = null,
            IReadOnlyList<ObjectStorageProviderDefinition>? providers = null,
            IReadOnlyDictionary<string, IObjectStorageBackend>? backends = null)
    {
        capProvider ??= new DefaultObjectStorageBackendCapProvider(new[] { "db" });
        var services = new ServiceCollection();

        var connectionString = db.Database.GetConnectionString()!;
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString).UseTimescaleDb());

        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton<BackendCapReader>(_ => BackendCapReader.CreateForTests());
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();
        services.AddScoped<DatabaseObjectStorageBackend>();
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());

        if (backends is not null)
        {
            services.AddScoped<IObjectStorageBackendResolver>(_ => new MapBackendResolver(backends));
        }
        else
        {
            services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(sp));
        }

        if (providers is not null)
        {
            var catalog = new ObjectStorageProviderCatalog(new SettableConfigView<ObjectStorageConfig>(), ManagedFeatureSet.None);
            catalog.Install(new ObjectStorageConfig([ObjectStorageProviderDefinition.BuiltInDatabase, .. providers]));
            services.AddSingleton(catalog);
        }

        services.AddSingleton(capProvider);
        services.AddLogging();
        services.AddStorageSwitch();

        var sp = services.BuildServiceProvider();
        var engine = sp.GetRequiredService<ObjectStorageMigrationEngine>();
        var cache = sp.GetRequiredService<ObjectStorageStateCache>();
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

            await engine.RunAsync(id, CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(nameof(No_op_self_migration_completes_through_cutover), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(3);
            final.CopiedObjects.Should().Be(3);
            final.Error.Should().BeNull();
            final.CompletedUtc.Should().NotBeNull();

            var setting = await verify.RuntimeSettings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == ObjectStorageStateCache.RuntimeSettingsCategory
                                       && r.Key == ObjectStorageStateCache.ActiveBackendKey);
            setting.Should().NotBeNull();
            setting!.Value.Should().Contain("db");

            cache.Get().ActiveBackend.Should().Be("db");
            cache.Get().SwitchOpen.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Cap_validation_refuses_when_any_object_exceeds_target_cap()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Cap_validation_refuses_when_any_object_exceeds_target_cap));

        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        source[("test-plugin", "big")] = [1, 2, 3, 4, 5];
        var target = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["db"] = new MapObjectStorageBackend(source),
            ["tiny"] = new MapObjectStorageBackend(target),
        };

        var (sp, _, engine, _, _) = BuildHarness(
            db, new StubCapProvider(name: "tiny", cap: 1L), [Bucket("tiny", "http://minio-b:9000")], backends);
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

            await engine.RunAsync(id, CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Cap_validation_refuses_when_any_object_exceeds_target_cap), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
            final.Error.Should().NotBeNull();
            final.Error!.Should().Contain("exceeds");
            final.Error.Should().Contain("big");
            target.Should().BeEmpty("sizes are checked before anything is copied");
        }
    }

    [Fact]
    public async Task A_switch_left_copying_by_a_stopped_replica_starts_again_from_the_beginning()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_switch_left_copying_by_a_stopped_replica_starts_again_from_the_beginning));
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
            CopiedObjects = 1,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (sp2, _, engine2, _, _) = BuildHarness(db);
        await using (sp2)
        {
            await engine2.RunAsync(id, CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(A_switch_left_copying_by_a_stopped_replica_starts_again_from_the_beginning), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.CopiedObjects.Should().Be(2);
        }
    }

    [Fact]
    public async Task Two_runs_of_the_same_switch_cut_over_once_and_leave_an_exact_copy()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Two_runs_of_the_same_switch_cut_over_once_and_leave_an_exact_copy));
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
                Task.Run(() => engineA.RunAsync(id, CancellationToken.None)),
                Task.Run(() => engineB.RunAsync(id, CancellationToken.None)));

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Two_runs_of_the_same_switch_cut_over_once_and_leave_an_exact_copy), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);

            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
            final.TotalObjects.Should().Be(3);
            final.CopiedObjects.Should().Be(3);
            final.Error.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_a_later_one_replaced_ends_without_a_trace_and_the_later_one_finishes(bool replacedRunFails)
    {
        var testName = $"{nameof(A_run_that_a_later_one_replaced_ends_without_a_trace_and_the_later_one_finishes)}_{replacedRunFails}";
        using var db = await TestDbContextFactory.CreateAsync(testName);
        const int count = ObjectStorageMigrationEngine.ProgressInterval + 50;
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        for (var i = 0; i < count; i++)
        {
            source[("plugin", $"object-{i}")] = [1];
        }

        var target = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        var firstCopies = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCopies = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReads = 0;
        Dictionary<string, IObjectStorageBackend> Backends(Func<Task> beforeCopy) => new()
        {
            ["old"] = new MapObjectStorageBackend(source)
            {
                BeforeRead = (ns, _, _) => ns == "plugin" ? beforeCopy() : Task.CompletedTask,
            },
            ["new"] = new MapObjectStorageBackend(target),
        };
        ObjectStorageProviderDefinition[] providers = [Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000")];
        var caps = new DefaultObjectStorageBackendCapProvider(new[] { "db", "old", "new" });
        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id, SourceBackend = "old", TargetBackend = "new", StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (firstServices, _, first, _, _) = BuildHarness(db, caps, providers, Backends(async () =>
        {
            firstReads++;
            firstCopies.TrySetResult();
            await secondCopies.Task;
            if (replacedRunFails)
            {
                throw new IOException("the replaced run lost its network");
            }
        }));
        var (secondServices, _, second, _, _) = BuildHarness(db, caps, providers, Backends(async () =>
        {
            secondCopies.TrySetResult();
            await firstEnded.Task;
        }));
        await using (firstServices)
        await using (secondServices)
        {
            var bound = TimeSpan.FromSeconds(30);
            var firstRun = first.RunAsync(id, CancellationToken.None);
            await firstCopies.Task.WaitAsync(bound);
            var secondRun = second.RunAsync(id, CancellationToken.None);
            await firstRun.WaitAsync(bound);

            using (var between = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false))
            {
                var open = await between.ObjectStorageMigrations.AsNoTracking().SingleAsync();
                open.Status.Should().Be(ObjectStorageMigrationStatus.Copying, "the later run goes on");
                open.CopiedObjects.Should().Be(0, "the replaced run records no progress");
                open.Error.Should().BeNull();
            }

            firstReads.Should().Be(replacedRunFails ? 1 : ObjectStorageMigrationEngine.ProgressInterval);
            (await ActiveBackendAsync(testName)).Should().NotBe("new");

            firstEnded.SetResult();
            await secondRun.WaitAsync(bound);
        }

        using var verify = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
        var final = await verify.ObjectStorageMigrations.AsNoTracking().SingleAsync();
        final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        final.CopiedObjects.Should().Be(count);
        target.Keys.Should().BeEquivalentTo(source.Keys);
        (await ActiveBackendAsync(testName)).Should().Be("new");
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

            await engine.RunAsync(id, CancellationToken.None);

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
    public async Task A_migration_deletes_what_the_target_holds_that_the_source_does_not_before_it_cuts_over()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_migration_deletes_what_the_target_holds_that_the_source_does_not_before_it_cuts_over));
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
            db, nameof(A_migration_deletes_what_the_target_holds_that_the_source_does_not_before_it_cuts_over),
            Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Done);
        target.Keys.Should().Equal(("plugin", "kept"));
    }

    [Fact]
    public async Task An_abort_during_the_copy_ends_the_run_at_the_next_progress_and_never_cuts_over()
    {
        const string testName = nameof(An_abort_during_the_copy_ends_the_run_at_the_next_progress_and_never_cuts_over);
        using var db = await TestDbContextFactory.CreateAsync(testName);
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        for (var i = 0; i < ObjectStorageMigrationEngine.ProgressInterval + 50; i++)
        {
            source[("plugin", $"object-{i}")] = [1];
        }

        var target = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        var reads = 0;
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(source)
            {
                BeforeRead = async (ns, _, _) =>
                {
                    if (ns == "plugin" && Interlocked.Increment(ref reads) == 1)
                    {
                        using var admin = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
                        await admin.ObjectStorageMigrations.ExecuteUpdateAsync(set => set
                            .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Failed)
                            .SetProperty(m => m.Error, "stopped"));
                    }
                },
            },
            ["new"] = new MapObjectStorageBackend(target),
        };

        var final = await RunPendingMigrationAsync(
            db, testName, Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        final.Error.Should().Be("stopped", "the run leaves the reason of the abort alone");
        final.CopiedObjects.Should().Be(0);
        reads.Should().Be(ObjectStorageMigrationEngine.ProgressInterval);
        (await ActiveBackendAsync(testName)).Should().NotBe("new");
    }

    [Fact]
    public async Task An_object_changed_after_it_was_copied_fails_the_switch_and_is_named()
    {
        const string testName = nameof(An_object_changed_after_it_was_copied_fails_the_switch_and_is_named);
        using var db = await TestDbContextFactory.CreateAsync(testName);
        var source = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        source[("plugin", "a")] = [1];
        source[("plugin", "b")] = [1];
        string? copied = null;
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(source)
            {
                BeforeRead = (ns, key, _) =>
                {
                    if (ns == "plugin" && copied is not null)
                    {
                        source[(ns, copied)] = [1, 2, 3];
                    }
                    else if (ns == "plugin")
                    {
                        copied = key;
                    }

                    return Task.CompletedTask;
                },
            },
            ["new"] = new MapObjectStorageBackend(new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>()),
        };

        var final = await RunPendingMigrationAsync(
            db, testName, Bucket("old", "http://minio-a:9000"), Bucket("new", "http://minio-b:9000"), backends);

        final.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        final.Error.Should().Contain($"(plugin, {copied})");
        (await ActiveBackendAsync(testName)).Should().NotBe("new");
    }

    private static async Task<string> ActiveBackendAsync(string testName)
    {
        using var verify = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false);
        return (await ObjectStorageAuthority.ReadAsync(verify, CancellationToken.None)).ActiveBackend;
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

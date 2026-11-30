using System.Collections.Concurrent;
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
public sealed class ObjectStorageMigrationSizeTests
{
    private static (ServiceProvider Sp, ObjectStorageMigrationEngine Engine, MigrationStatusCache Cache, SizeRecordingBackend Target)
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

        var target = new SizeRecordingBackend();
        services.AddSingleton(target);

        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());
        services.AddKeyedScoped<IObjectStorageBackend>("sizespy", (sp, _) =>
        {
            target.Bind(sp.GetRequiredService<DatabaseObjectStorageBackend>());
            return target;
        });

        services.AddSingleton<MigrationStatusCache>();
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
            sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db", "sizespy" }));
        services.AddSingleton<IObjectStorageBackendCapProvider>(new DefaultObjectStorageBackendCapProvider(new[] { "db", "sizespy" }));
        services.AddLogging();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();

        var sp = services.BuildServiceProvider();
        return (sp, sp.GetRequiredService<ObjectStorageMigrationEngine>(), sp.GetRequiredService<MigrationStatusCache>(), target);
    }

    private static async Task SeedSourceAsync(
        ReeveDbContext db,
        params (string Ns, string Key, byte[] Payload, bool Sensitive)[] objects)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        var backend = new DatabaseObjectStorageBackend(db, encryptor, BackendCapReader.CreateForTests());
        foreach (var (ns, key, payload, sensitive) in objects)
        {
            await using var src = new MemoryStream(payload, writable: false);
            await backend.WriteAsync(ns, key, src, payload.Length, sensitive, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Copy_streams_with_known_size_without_buffering_whole_object()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Copy_streams_with_known_size_without_buffering_whole_object));

        var plainPayload = Encoding.UTF8.GetBytes("this-object-is-not-sensitive");
        var secretPayload = Encoding.UTF8.GetBytes("top-secret");
        await SeedSourceAsync(db,
            ("plain", "doc", plainPayload, false),
            ("secret", "cred", secretPayload, true));

        var id = Guid.NewGuid();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = "db",
            TargetBackend = "sizespy",
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Pending,
            CopiedObjects = 0,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var (sp, engine, _, target) = BuildHarness(db);
        await using (sp)
        {
            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Copy_streams_with_known_size_without_buffering_whole_object), ensureFresh: false);
            var final = await verify.ObjectStorageMigrations.AsNoTracking().FirstAsync(m => m.Id == id);
            final.Status.Should().Be(ObjectStorageMigrationStatus.Done);

            var snap = await verify.ObjectStorageMigrationObjects.AsNoTracking()
                .Where(o => o.MigrationId == id)
                .Select(o => new { o.Namespace, o.Key, o.Size, o.Sensitive })
                .ToListAsync();
            snap.Should().Contain(o => o.Namespace == "plain" && o.Key == "doc" && o.Size == plainPayload.Length);
            snap.Should().Contain(o => o.Namespace == "secret" && o.Key == "cred" && o.Size == secretPayload.Length);

            target.SizeHintFor("plain", "doc").Should().Be(plainPayload.Length,
                "the copy step must stream a non-sensitive object with a known length, not size: null");

            target.TryGetSizeHint("secret", "cred", out var sensitiveHint).Should().BeTrue(
                "the sensitive object must have been copied to the target (buffer-encrypt path exercised)");
            sensitiveHint.Should().BeNull(
                "a sensitive object is always whole-buffer encrypted; the recorded size hint must be null");
        }
    }

    private sealed class SizeRecordingBackend : IObjectStorageBackend
    {
        private IObjectStorageBackend? _inner;
        private readonly ConcurrentDictionary<(string Ns, string Key), long?> _sizeHints = new();

        public void Bind(IObjectStorageBackend inner) => _inner = inner;

        private IObjectStorageBackend Inner => _inner ?? throw new InvalidOperationException("SizeRecordingBackend not bound.");

        public string Name => "sizespy";
        public long MaxObjectSizeBytes => Inner.MaxObjectSizeBytes;

        public long? SizeHintFor(string ns, string key)
            => _sizeHints.TryGetValue((ns, key), out var size) ? size : null;

        public bool TryGetSizeHint(string ns, string key, out long? size)
            => _sizeHints.TryGetValue((ns, key), out size);

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
            => Inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
            => Inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            _sizeHints[(ns, key)] = size;
            return Inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
            => Inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default)
            => Inner.EnumerateAsync(ns, ct);
    }
}

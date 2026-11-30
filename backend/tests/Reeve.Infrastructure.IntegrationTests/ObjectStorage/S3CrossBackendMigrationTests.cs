using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class S3CrossBackendMigrationTests : IAsyncLifetime
{
    private readonly MinioContainerFixture _minio = new();
    private string _bucket = string.Empty;

    public async ValueTask InitializeAsync()
    {
        await _minio.InitializeAsync().ConfigureAwait(false);
        if (!_minio.Started)
        {
            return;
        }
        _bucket = $"reeve-migration-{Guid.NewGuid():N}".ToLowerInvariant();
        await S3TestHelpers.EnsureBucketAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_minio.Started)
        {
            try
            {
                await S3TestHelpers.PurgeBucketAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await _minio.DisposeAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task DB_to_S3_migration_preserves_sensitive_flag_round_trip_decrypts()
    {
        _minio.SkipIfUnavailable();

        using var db = await TestDbContextFactory.CreateAsync(nameof(DB_to_S3_migration_preserves_sensitive_flag_round_trip_decrypts));

        var plainPayload = Encoding.UTF8.GetBytes("plain-content");
        var sensitivePayload = Encoding.UTF8.GetBytes("super-secret-fabric-key");
        await SeedDbSourceAsync(db,
            ("matter-plugin", "config", plainPayload, false),
            ("matter-plugin", "fabric/abc", sensitivePayload, true));

        var (sp, engine, cache, s3) = BuildHarness(db);
        await using (sp)
        {
            var id = Guid.NewGuid();
            db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
            {
                Id = id,
                SourceBackend = "db",
                TargetBackend = "s3",
                TargetConfig = "{}",
                Status = ObjectStorageMigrationStatus.Pending,
                CopiedObjects = 0,
                StartedUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            await engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(DB_to_S3_migration_preserves_sensitive_flag_round_trip_decrypts), ensureFresh: false);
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

            cache.ActiveBackend.Should().Be("s3");

            await using var plainRead = await s3.OpenReadAsync("matter-plugin", "config", CancellationToken.None);
            plainRead.Should().NotBeNull();
            using var plainMs = new MemoryStream();
            await plainRead!.CopyToAsync(plainMs);
            plainMs.ToArray().Should().Equal(plainPayload);

            await using var sensRead = await s3.OpenReadAsync("matter-plugin", "fabric/abc", CancellationToken.None);
            sensRead.Should().NotBeNull();
            using var sensMs = new MemoryStream();
            await sensRead!.CopyToAsync(sensMs);
            sensMs.ToArray().Should().Equal(sensitivePayload);

            var rawSensitive = await S3TestHelpers.GetRawObjectAsync(
                _minio.Endpoint,
                MinioContainerFixture.AccessKey,
                MinioContainerFixture.SecretKey,
                _bucket,
                S3ObjectStorageBackend.BuildObjectKey("reeve", "matter-plugin", "fabric/abc"));
            rawSensitive.Should().NotEqual(sensitivePayload, "sensitive payload must not land in S3 as plaintext");
            rawSensitive.Length.Should().BeGreaterThan(sensitivePayload.Length);

            var rawPlain = await S3TestHelpers.GetRawObjectAsync(
                _minio.Endpoint,
                MinioContainerFixture.AccessKey,
                MinioContainerFixture.SecretKey,
                _bucket,
                S3ObjectStorageBackend.BuildObjectKey("reeve", "matter-plugin", "config"));
            rawPlain.Should().Equal(plainPayload);
        }
    }

    private (ServiceProvider Sp, ObjectStorageMigrationEngine Engine, MigrationStatusCache Cache, S3ObjectStorageBackend S3)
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

        services.AddSingleton<S3BackendConfigReader>(_ => new S3BackendConfigReader(new S3ConnectionConfig(
            Endpoint: _minio.Endpoint,
            Region: "us-east-1",
            Bucket: _bucket,
            AccessKey: MinioContainerFixture.AccessKey,
            SecretKey: MinioContainerFixture.SecretKey,
            Prefix: "reeve",
            ForcePathStyle: true)));
        services.AddHostTlsTrust(new ConfigurationBuilder().Build());
        services.AddSingleton<IS3ClientFactory, DefaultS3ClientFactory>();
        services.AddSingleton<S3ObjectStorageBackend>();
        services.AddKeyedSingleton<IObjectStorageBackend>("s3", (sp, _) => sp.GetRequiredService<S3ObjectStorageBackend>());

        services.AddSingleton<MigrationStatusCache>();
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
            sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db", "s3" }));
        services.AddSingleton<IObjectStorageBackendCapProvider>(sp =>
            new RegisteredBackendCapProvider(sp.GetRequiredService<BackendCapReader>(), new[] { "db", "s3" }));

        services.AddLogging();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();

        var sp2 = services.BuildServiceProvider();
        var engine = sp2.GetRequiredService<ObjectStorageMigrationEngine>();
        var cache = sp2.GetRequiredService<MigrationStatusCache>();
        var s3 = sp2.GetRequiredService<S3ObjectStorageBackend>();
        return (sp2, engine, cache, s3);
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
}

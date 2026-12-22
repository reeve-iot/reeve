using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Contracts;
using Reeve.Infrastructure.ObjectStorage;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal sealed class ObjectStorageReplica : IAsyncDisposable
{
    internal const string Subsystem = "switch-test";
    internal const string Namespace = "core:" + Subsystem;

    private readonly string[] _pools;

    private ObjectStorageReplica(ServiceProvider services, ObjectStorageHold hold, string[] pools)
    {
        Services = services;
        Hold = hold;
        _pools = pools;
    }

    public ServiceProvider Services { get; }
    public ObjectStorageHold Hold { get; }
    public ObjectStorageMigrationEngine Engine => Services.GetRequiredService<ObjectStorageMigrationEngine>();
    public MigrationStatusCache Cache => Services.GetRequiredService<MigrationStatusCache>();
    public FilesystemObjectStorageBackend Fs => Services.GetRequiredService<FilesystemObjectStorageBackend>();

    public static ObjectStorageReplica Build(
        ReeveDbContext db, string fsRoot, int? mainPoolSize = null, TimeSpan? sharedWaitTimeout = null,
        IObjectStorageConnectionRecovery? connectionRecovery = null, bool databaseBackedCaps = false, bool managed = true)
    {
        if (!managed)
        {
            SeedStoredFilesystemProvider(db, fsRoot);
        }

        var hold = new ObjectStorageHold();
        var services = new ServiceCollection();
        services.AddLogging();
        var name = "replica-" + Guid.NewGuid().ToString("N");
        var main = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = true,
            ApplicationName = name,
        };
        if (mainPoolSize is { } size)
        {
            main.MaxPoolSize = size;
            main.Timeout = 3;
        }

        var gate = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = true,
            ApplicationName = name + "-object-storage",
        }.ConnectionString;
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(main.ConnectionString));
        services.AddDbContextFactory<ObjectStorageGateDbContext>(o => o.UseNpgsql(gate));
        if (sharedWaitTimeout is { } wait)
        {
            services.Configure<ObjectStorageGateOptions>(o => o.SharedWaitTimeout = wait);
        }

        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton(sp => databaseBackedCaps
            ? new BackendCapReader(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendCapReader>.Instance)
            : BackendCapReader.CreateForTests());
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();
        services.AddScoped<DatabaseObjectStorageBackend>();
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) =>
            new HeldBackend(sp.GetRequiredService<DatabaseObjectStorageBackend>(), hold));
        services.AddSingleton(_ => new FilesystemBackendConfigReader(fsRoot));
        services.AddSingleton(_ =>
        {
            var catalog = new ObjectStorageProviderCatalog(new SettableConfigView<ObjectStorageConfig>(), ManagedFeatureSet.None);
            catalog.Install(new ObjectStorageConfig([
                ObjectStorageProviderDefinition.BuiltInDatabase,
                new ObjectStorageProviderDefinition { Name = "fs", Kind = ObjectStorageProviderKind.Filesystem, RootPath = fsRoot },
            ]));
            return catalog;
        });
        services.AddSingleton(sp => new FilesystemObjectStorageBackend(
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
        if (connectionRecovery is not null)
        {
            services.AddSingleton(connectionRecovery);
        }

        services.AddScoped<IObjectStorageGate>(sp => ActivatorUtilities.CreateInstance<ObjectStorageGate>(sp));
        services.AddScoped<IObjectStorageProvider, ObjectStorageProvider>();
        services.AddSingleton<IMigrationFence, PlainMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();
        var feature = Substitute.For<IFeatureConfig<ObjectStorageConfig>>();
        feature.IsManaged.Returns(managed);
        services.AddSingleton(feature);
        services.AddSingleton<IDeploymentCapabilities>(DeploymentCapabilities.All);
        services.AddScoped<IObjectStorageAdministrationService, ObjectStorageAdministrationService>();
        return new ObjectStorageReplica(services.BuildServiceProvider(), hold, [main.ConnectionString, gate]);
    }

    private static void SeedStoredFilesystemProvider(ReeveDbContext db, string fsRoot)
    {
        if (db.ObjectStorageProviders.AsNoTracking().Any(p => p.Name == "fs"))
        {
            return;
        }

        var definition = new ObjectStorageProviderDefinition { Name = "fs", Kind = ObjectStorageProviderKind.Filesystem, RootPath = fsRoot };
        db.ObjectStorageProviders.Add(new ObjectStorageProviderEntity
        {
            Name = "fs",
            Kind = ObjectStorageProviderKind.Filesystem,
            Settings = ObjectStorageProviderStorage.EncodeSettings(definition),
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();
    }

    public static ObjectStorageMigrationEntity NewMigration(string status) => new()
    {
        Id = Guid.NewGuid(),
        SourceBackend = "db",
        TargetBackend = "fs",
        TargetConfig = "{}",
        Status = status,
        CopiedObjects = 0,
        StartedUtc = DateTimeOffset.UtcNow,
        CompletedUtc = ObjectStorageMigrationStatus.IsTerminal(status) ? DateTimeOffset.UtcNow : null,
    };

    public async Task PutAsync(string key, byte[] bytes, string subsystem = Subsystem)
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore(subsystem).PutBytesAsync(key, bytes);
    }

    public async Task<byte[]?> GetAsync(string key)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore(Subsystem).GetBytesAsync(key);
    }

    public async Task WriteFsDirectlyAsync(string key, byte[] bytes)
    {
        await using var source = new MemoryStream(bytes, writable: false);
        await Fs.WriteAsync(Namespace, key, source, bytes.Length, sensitive: false, CancellationToken.None);
    }

    public Task<Guid> StartSwitchToFsAsync(string fsRoot) => StartSwitchAsync("fs");

    public async Task<Guid> StartSwitchAsync(string target)
    {
        using var scope = Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>()
            .StartSwitchAsync(new SwitchBackendRequest(target, MigrateExistingData: true));
        return result.MigrationId;
    }

    public async Task<long> PurgeAsync()
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>().PurgeOldBackendAsync();
    }

    public async Task<ObjectStorageBackendStateDto> GetBackendStateAsync()
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>().GetBackendStateAsync();
    }

    public async Task<string> StatusAsync(Guid id)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .AsNoTracking().Where(m => m.Id == id).Select(m => m.Status).SingleAsync();
    }

    public async Task<Guid> InsertMigrationAsync(string status, string? activeBackendAfter = null)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = NewMigration(status);
        db.ObjectStorageMigrations.Add(row);
        await db.SaveChangesAsync();
        if (activeBackendAfter is not null)
        {
            await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>().SetAsync(
                MigrationStatusCache.RuntimeSettingsCategory, MigrationStatusCache.ActiveBackendKey,
                activeBackendAfter, sensitive: false);
        }

        return row.Id;
    }

    public async Task<int> TerminateGateHoldersAsync()
    {
        using var scope = Services.CreateScope();
        var killer = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await killer.Database.SqlQueryRaw<int>(
            "SELECT count(pg_terminate_backend(h.pid))::int AS \"Value\" FROM (SELECT l.pid FROM pg_locks l " +
            "WHERE l.locktype = 'advisory' AND l.granted AND l.pid <> pg_backend_pid() " +
            "AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database()) " +
            $"AND l.classid::bigint = ((hashtextextended('{ObjectStorageAuthority.GateLockName}', 0) >> 32) & 4294967295) " +
            $"AND l.objid::bigint = (hashtextextended('{ObjectStorageAuthority.GateLockName}', 0) & 4294967295) " +
            "OFFSET 0) h")
            .SingleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Hold.Release();
        await Services.DisposeAsync();
        foreach (var pool in _pools)
        {
            await using var pooled = new NpgsqlConnection(pool);
            NpgsqlConnection.ClearPool(pooled);
        }
    }

    private sealed class HeldBackend : IDatabaseResidentObjectStorageBackend
    {
        private readonly IObjectStorageBackend _inner;
        private readonly DatabaseObjectStorageBackend _unbound;
        private readonly ObjectStorageHold _hold;

        public HeldBackend(DatabaseObjectStorageBackend inner, ObjectStorageHold hold)
            : this(inner, inner, hold)
        {
        }

        private HeldBackend(IObjectStorageBackend inner, DatabaseObjectStorageBackend unbound, ObjectStorageHold hold)
        {
            _inner = inner;
            _unbound = unbound;
            _hold = hold;
        }

        public string Name => _inner.Name;
        public long MaxObjectSizeBytes => _inner.MaxObjectSizeBytes;

        public IObjectStorageBackend BindTo(ReeveDbContext db) => new HeldBackend(_unbound.BindTo(db), _unbound, _hold);

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            _inner.GetMetadataAsync(ns, key, ct);

        public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
        {
            await _hold.PassAsync(isWrite: false);
            return await _inner.OpenReadAsync(ns, key, ct);
        }

        public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            await _hold.PassAsync(isWrite: true);
            await _inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => _inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) => _inner.EnumerateAsync(ns, ct);
    }
}

internal sealed class ObjectStorageHold
{
    private readonly object _sync = new();
    private TaskCompletionSource? _release;
    private bool _writes;

    private TaskCompletionSource _entered = NewSource();

    public Task Entered => _entered.Task;

    public void ArmWrites() => Arm(writes: true);

    public void ArmReads() => Arm(writes: false);

    public void Release()
    {
        lock (_sync)
        {
            _release?.TrySetResult();
            _release = null;
        }
    }

    public Task PassAsync(bool isWrite)
    {
        TaskCompletionSource release;
        lock (_sync)
        {
            if (_release is null || _writes != isWrite || _entered.Task.IsCompleted)
            {
                return Task.CompletedTask;
            }

            release = _release;
            _entered.TrySetResult();
        }

        return release.Task;
    }

    private void Arm(bool writes)
    {
        lock (_sync)
        {
            _writes = writes;
            _release = NewSource();
            _entered = NewSource();
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

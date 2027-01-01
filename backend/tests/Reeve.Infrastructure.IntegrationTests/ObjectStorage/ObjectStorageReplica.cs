using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Contracts;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal sealed class ObjectStorageReplica : IAsyncDisposable
{
    internal const string Subsystem = "switch-test";
    internal const string Namespace = "core:" + Subsystem;

    private readonly string _pool;

    private ObjectStorageReplica(IServiceProvider services, ObjectStorageHold hold, string replicaId, string pool)
    {
        Services = services;
        Hold = hold;
        ReplicaId = replicaId;
        _pool = pool;
    }

    public IServiceProvider Services { get; }
    public string ReplicaId { get; }
    public ObjectStorageHold Hold { get; }
    public ObjectStorageMigrationEngine Engine => Services.GetRequiredService<ObjectStorageMigrationEngine>();
    public ObjectStorageStateCache States => Services.GetRequiredService<ObjectStorageStateCache>();
    public FakeClusterBus Bus => Services.GetRequiredService<FakeClusterBus>();
    public StorageSwitchTime Time => Services.GetRequiredService<StorageSwitchTime>();
    public StorageSwitchPeers Peers => Services.GetRequiredService<StorageSwitchPeers>();
    public IBackendCluster Cluster => Services.GetRequiredService<IBackendCluster>();
    public FilesystemObjectStorageBackend Fs => Services.GetRequiredService<FilesystemObjectStorageBackend>();

    public static ObjectStorageReplica Build(
        ReeveDbContext db, string fsRoot, bool databaseBackedCaps = false, bool managed = true)
    {
        if (!managed)
        {
            SeedStoredFilesystemProvider(db, fsRoot);
        }

        var name = "replica-" + Guid.NewGuid().ToString("N");
        var main = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = true,
            ApplicationName = name,
        };
        var hold = new ObjectStorageHold();
        var services = new ServiceCollection();
        services.AddLogging();
        AddStorage(services, main.ConnectionString, fsRoot, hold, databaseBackedCaps, managed);
        services.AddStorageSwitch(name);
        services.AddScoped<StorageSwitchStep>();
        services.AddSingleton(Substitute.For<IBackendCluster>());
        return new ObjectStorageReplica(services.BuildServiceProvider(), hold, name, main.ConnectionString);
    }

    public static ObjectStorageReplica Of(IServiceProvider services, string replicaId) =>
        new(services, services.GetRequiredService<ObjectStorageHold>(), replicaId, string.Empty);

    public static void AddStorage(
        IServiceCollection services,
        string connectionString,
        string fsRoot,
        ObjectStorageHold hold,
        bool databaseBackedCaps = false,
        bool managed = true)
    {
        services.AddSingleton(hold);
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString).UseTimescaleDb());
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
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(sp));
        services.AddSingleton<IObjectStorageBackendCapProvider>(sp =>
            new RegisteredBackendCapProvider(sp.GetRequiredService<BackendCapReader>(), new[] { "db", "fs" }));
        services.AddScoped<IObjectStorageProvider, ObjectStorageProvider>();
        var feature = Substitute.For<IFeatureConfig<ObjectStorageConfig>>();
        feature.IsManaged.Returns(managed);
        services.AddSingleton(feature);
        services.AddSingleton<IDeploymentCapabilities>(DeploymentCapabilities.All);
        services.AddScoped<IObjectStorageAdministrationService, ObjectStorageAdministrationService>();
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
        CompletedUtc = ObjectStorageMigrationStatus.IsNonTerminal(status) ? null : DateTimeOffset.UtcNow,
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

    public async Task<Guid> StartSwitchAsync(string target)
    {
        using var scope = Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>()
            .StartSwitchAsync(new SwitchBackendRequest(target, MigrateExistingData: true));
        return result.MigrationId;
    }

    public async Task<StepOutcome> RunStepAsync(CancellationToken stop = default)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<StorageSwitchStep>().RunAsync(stop);
    }

    public async Task AbortAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>().AbortMigrationAsync(Guid.NewGuid());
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

    public async Task<string> StatusAsync(Guid id) => (await RowAsync(id)).Status;

    public async Task<ObjectStorageMigrationEntity> RowAsync(Guid id)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
            .AsNoTracking().SingleAsync(m => m.Id == id);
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
                ObjectStorageStateCache.RuntimeSettingsCategory, ObjectStorageStateCache.ActiveBackendKey,
                activeBackendAfter, sensitive: false);
        }

        return row.Id;
    }

    public async ValueTask DisposeAsync()
    {
        Hold.Release();
        await ((ServiceProvider)Services).DisposeAsync();
        await using var pooled = new NpgsqlConnection(_pool);
        NpgsqlConnection.ClearPool(pooled);
    }

    private sealed class HeldBackend(IObjectStorageBackend inner, ObjectStorageHold hold) : IObjectStorageBackend
    {
        public string Name => inner.Name;
        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
        {
            await hold.PassAsync(isWrite: false);
            return await inner.OpenReadAsync(ns, key, ct);
        }

        public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            await hold.PassAsync(isWrite: true);
            await inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) => inner.EnumerateAsync(ns, ct);
    }
}

internal sealed class ObjectStorageHold
{
    private readonly object _sync = new();
    private TaskCompletionSource? _release;
    private bool _writes;
    private int _passing;

    private TaskCompletionSource _entered = NewSource();

    public Task Entered => _entered.Task;

    public void ArmWrites() => Arm(writes: true);

    public void ArmReads(int passing = 0) => Arm(writes: false, passing);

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

            if (_passing-- > 0)
            {
                return Task.CompletedTask;
            }

            release = _release;
            _entered.TrySetResult();
        }

        return release.Task;
    }

    private void Arm(bool writes, int passing = 0)
    {
        lock (_sync)
        {
            _writes = writes;
            _passing = passing;
            _release = NewSource();
            _entered = NewSource();
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

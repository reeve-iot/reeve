using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed partial class ObjectStorageAdministrationService : IObjectStorageAdministrationService
{
    private const string ProbeSubsystem = "admin-probe";
    private const string ProbeKey = "probe";
    private const string AbortError = "Stopped by a person.";
    private const string AbortAuditAction = "storage.migration.aborted";
    private static readonly byte[] ProbePayload = Encoding.UTF8.GetBytes("ok");

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ObjectStorageStateFollower _follower;
    private readonly IBackendCluster _cluster;
    private readonly IDeploymentCapabilities _capabilities;
    private readonly ILogger<ObjectStorageAdministrationService> _logger;
    private readonly TimeProvider _timeProvider;

    public ObjectStorageAdministrationService(
        IServiceScopeFactory scopeFactory,
        ObjectStorageStateFollower follower,
        IBackendCluster cluster,
        IDeploymentCapabilities capabilities,
        ILogger<ObjectStorageAdministrationService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _follower = follower ?? throw new ArgumentNullException(nameof(follower));
        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ObjectStorageBackendStateDto> GetBackendStateAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var state = await ObjectStorageAuthority.ReadAsync(db, ct).ConfigureAwait(false);
        var providers = await LoadProvidersAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        var probe = await ProbeAsync(scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>(), ct).ConfigureAwait(false);

        return new ObjectStorageBackendStateDto(
            ActiveBackend: state.ActiveBackend,
            Providers: providers.Select(ToDto).ToList(),
            Health: probe);
    }

    public async Task<ObjectStorageMigrationStateDto> GetMigrationStateAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var latest = await db.ObjectStorageMigrations
            .AsNoTracking()
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (latest is null)
        {
            return new ObjectStorageMigrationStateDto(
                Id: null,
                Status: null,
                SourceBackend: null,
                TargetBackend: null,
                TotalObjects: null,
                CopiedObjects: null,
                Error: null,
                StartedUtc: null,
                CompletedUtc: null);
        }

        return new ObjectStorageMigrationStateDto(
            Id: latest.Id,
            Status: latest.Status,
            SourceBackend: latest.SourceBackend,
            TargetBackend: latest.TargetBackend,
            TotalObjects: latest.TotalObjects,
            CopiedObjects: latest.CopiedObjects,
            Error: latest.Error,
            StartedUtc: latest.StartedUtc,
            CompletedUtc: latest.CompletedUtc);
    }

    public async Task<ObjectStorageProviderDto> AddProviderAsync(ObjectStorageProviderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<IFeatureConfig<ObjectStorageConfig>>().EnsureWritable();
        var name = request.Name?.Trim() ?? string.Empty;
        var kind = ParseKind(request.Kind, name);
        var provider = Build(name, kind, request, request.SecretKey);

        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await BeginExclusiveAsync(db, ct).ConfigureAwait(false);
        var context = await ReadContextAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        Refuse(ObjectStorageProviderRules.Add(context, provider), name);

        var now = _timeProvider.GetUtcNow();
        db.ObjectStorageProviders.Add(ToEntity(scope.ServiceProvider, provider, now, now));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var safeName = LogValue.Safe(name);
            LogProviderAdded(_logger, safeName, kind);
        }
        return ToDto(provider with { Origin = ObjectStorageProviderOrigin.Database });
    }

    public async Task<ObjectStorageProviderDto> UpdateProviderAsync(
        string name, ObjectStorageProviderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<IFeatureConfig<ObjectStorageConfig>>().EnsureWritable();

        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await BeginExclusiveAsync(db, ct).ConfigureAwait(false);
        var context = await ReadContextAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        var existing = context.Find(name);
        Refuse(existing is null ? ProviderRefusal.NotFound : null, name);

        if (request.Kind is not null && ParseKind(request.Kind, name) != existing!.Kind)
        {
            Refuse(ProviderRefusal.InvalidSettings, name);
        }

        var secret = string.IsNullOrEmpty(request.SecretKey) ? existing!.SecretKey : request.SecretKey;
        var updated = Build(name, existing!.Kind, request, secret);
        Refuse(ObjectStorageProviderRules.Edit(context, name, updated), name);

        var now = _timeProvider.GetUtcNow();
        var row = await db.ObjectStorageProviders.FirstOrDefaultAsync(p => p.Name == name, ct).ConfigureAwait(false);
        if (row is null)
        {
            db.ObjectStorageProviders.Add(ToEntity(scope.ServiceProvider, updated, now, now));
        }
        else
        {
            var replacement = ToEntity(scope.ServiceProvider, updated, row.CreatedUtc, now);
            row.Settings = replacement.Settings;
            row.SecretCiphertext = replacement.SecretCiphertext;
            row.UpdatedUtc = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var safeName = LogValue.Safe(name);
            LogProviderUpdated(_logger, safeName);
        }
        return ToDto(updated with { Origin = ObjectStorageProviderOrigin.Database });
    }

    public async Task RemoveProviderAsync(string name, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<IFeatureConfig<ObjectStorageConfig>>().EnsureWritable();

        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await BeginExclusiveAsync(db, ct).ConfigureAwait(false);
        var context = await ReadContextAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        Refuse(ObjectStorageProviderRules.Remove(context, name), name);

        var row = await db.ObjectStorageProviders.FirstOrDefaultAsync(p => p.Name == name, ct).ConfigureAwait(false);
        Refuse(row is null ? ProviderRefusal.NotFound : null, name);
        db.ObjectStorageProviders.Remove(row!);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var safeName = LogValue.Safe(name);
            LogProviderRemoved(_logger, safeName);
        }
    }

    public async Task<SwitchBackendResult> StartSwitchAsync(SwitchBackendRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default)
    {
        _capabilities.Ensure(CapabilitySwitches.HostOperations, caller, "Switching the object storage backend is refused.");
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.TargetProvider))
        {
            throw new BackendSwitchRefusedException("Target provider must be specified.");
        }

        if (!request.MigrateExistingData)
        {
            throw new BackendSwitchRefusedException(
                "Backend switch refused: 'migrateExistingData' must be true. " +
                "Switching backends without data migration would orphan existing objects.");
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var tx = await BeginExclusiveAsync(db, ct).ConfigureAwait(false);
        var context = await ReadContextAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        Refuse(ObjectStorageProviderRules.Switch(context, request.TargetProvider), request.TargetProvider);

        var target = context.Find(request.TargetProvider)!;
        if (target.Kind == ObjectStorageProviderKind.Filesystem)
        {
            ValidateFilesystemRoot(target.RootPath, target.Name);
        }

        var source = context.ActiveProvider;
        var id = Guid.NewGuid();
        var now = _timeProvider.GetUtcNow();

        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = id,
            SourceBackend = source,
            TargetBackend = target.Name,
            TargetConfig = "{}",
            Status = ObjectStorageMigrationStatus.Pending,
            TotalObjects = null,
            CopiedObjects = 0,
            Error = null,
            StartedUtc = now,
            CompletedUtc = null,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var recorded = await ProviderLocationLedger.ReadAsync(db, ct).ConfigureAwait(false);
        var started = context with { LatestMigration = new ProviderMigration(source, target.Name, ObjectStorageMigrationStatus.Pending) };
        await ProviderLocationLedger.WriteIfChangedAsync(
            db,
            recorded,
            ProviderLocationLedger.Reconciled(started, recorded.Where(pair => pair.Key != target.Name).ToDictionary(), context.Find),
            now,
            ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        await _follower.AnnounceAsync().ConfigureAwait(false);
        LogBackendSwitchInitiated(_logger, source, target.Name, id);
        await AskForRunAsync(id).ConfigureAwait(false);

        return new SwitchBackendResult(id, ObjectStorageMigrationStatus.Pending);
    }

    private async Task AskForRunAsync(Guid switchId)
    {
        try
        {
            await _cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(StorageSwitchStep.Name).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogRunNotAsked(_logger, exception, switchId);
        }
    }

    private static async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginExclusiveAsync(
        ReeveDbContext db, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await ObjectStorageAuthority.TryTakeMigrationMutexAsync(db, ct).ConfigureAwait(false))
        {
            await tx.DisposeAsync().ConfigureAwait(false);
            throw Busy();
        }

        return tx;
    }

    private static StorageProviderRefusedException Busy() => new(
        "storage_busy", "Another storage change is starting or a purge is running. Retry once it has finished.");

    private static async Task<ProviderRuleContext> ReadContextAsync(
        IServiceProvider services, ReeveDbContext db, CancellationToken ct)
    {
        var providers = await LoadProvidersAsync(services, db, ct).ConfigureAwait(false);
        return await ProviderRuleContextReader.ReadAsync(db, providers, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ObjectStorageProviderDefinition>> LoadProvidersAsync(
        IServiceProvider services, ReeveDbContext db, CancellationToken ct)
    {
        if (services.GetRequiredService<IFeatureConfig<ObjectStorageConfig>>().IsManaged)
        {
            return services.GetRequiredService<ObjectStorageProviderCatalog>().Current.Providers;
        }

        var rows = await db.ObjectStorageProviders.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var encryptor = services.GetRequiredService<RuntimeSettingsEncryptor>();
        var logger = services.GetRequiredService<ILogger<ObjectStorageAdministrationService>>();
        var stored = rows
            .Select(row => ObjectStorageProviderStorage.Decode(row, encryptor, logger))
            .OfType<ObjectStorageProviderDefinition>();
        return ObjectStorageProviderCatalog.Compose(stored).Providers;
    }

    private static void Refuse(ProviderRefusal? refusal, string name)
    {
        if (refusal is { } reason)
        {
            throw new StorageProviderRefusedException(reason.Code(), reason.Detail(name));
        }
    }

    private static ObjectStorageProviderKind ParseKind(string? kind, string name)
    {
        if (Enum.TryParse<ObjectStorageProviderKind>(kind, ignoreCase: true, out var parsed)
            && parsed != ObjectStorageProviderKind.Database)
        {
            return parsed;
        }

        throw new StorageProviderRefusedException(ProviderRefusal.InvalidSettings.Code(), ProviderRefusal.InvalidSettings.Detail(name));
    }

    private static ObjectStorageProviderDefinition Build(
        string name, ObjectStorageProviderKind kind, ObjectStorageProviderRequest request, string? secret) => new()
    {
        Name = name,
        Kind = kind,
        Origin = ObjectStorageProviderOrigin.Database,
        RootPath = request.RootPath,
        Endpoint = request.Endpoint,
        Region = request.Region,
        Bucket = request.Bucket,
        AccessKey = request.AccessKey,
        SecretKey = secret,
        Prefix = request.Prefix,
        ForcePathStyle = request.ForcePathStyle,
    };

    private static ObjectStorageProviderEntity ToEntity(
        IServiceProvider services, ObjectStorageProviderDefinition provider, DateTimeOffset createdUtc, DateTimeOffset updatedUtc) => new()
    {
        Name = provider.Name,
        Kind = provider.Kind,
        Settings = ObjectStorageProviderStorage.EncodeSettings(provider),
        SecretCiphertext = ObjectStorageProviderStorage.EncryptSecret(services.GetRequiredService<RuntimeSettingsEncryptor>(), provider),
        CreatedUtc = createdUtc,
        UpdatedUtc = updatedUtc,
    };

    private static ObjectStorageProviderDto ToDto(ObjectStorageProviderDefinition provider) => new(
        Name: provider.Name,
        Kind: provider.Kind.ToString().ToLowerInvariant(),
        Origin: provider.Origin switch
        {
            ObjectStorageProviderOrigin.BuiltIn => ObjectStorageProviderOrigins.BuiltIn,
            ObjectStorageProviderOrigin.Managed => ObjectStorageProviderOrigins.Managed,
            _ => ObjectStorageProviderOrigins.Database,
        },
        RootPath: provider.RootPath,
        Endpoint: provider.Endpoint,
        Region: provider.Region,
        Bucket: provider.Bucket,
        AccessKey: provider.AccessKey,
        Prefix: provider.Prefix,
        ForcePathStyle: provider.ForcePathStyle,
        SecretKeySet: !string.IsNullOrEmpty(provider.SecretKey));

    private static void ValidateFilesystemRoot(string? rootPath, string name)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            throw new StorageProviderRefusedException(
                "storage_provider_root_unusable",
                $"Switch to provider '{name}': rootPath '{rootPath}' does not exist or is not a directory. " +
                "Create the directory and ensure the application user has read/write access before retrying.");
        }

        try
        {
            var probe = Path.Combine(rootPath, ".storage-write-probe." + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new StorageProviderRefusedException(
                "storage_provider_root_unusable", $"Switch to provider '{name}': rootPath '{rootPath}' is not writable. " + ex.Message);
        }
    }

    public async Task<long> PurgeOldBackendAsync(CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default)
    {
        _capabilities.Ensure(CapabilitySwitches.HostOperations, caller, "Purging the old object storage backend is refused.");
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var resolver = scope.ServiceProvider.GetRequiredService<IObjectStorageBackendResolver>();

        using var lockScope = _scopeFactory.CreateScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var lockTx = await lockDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await ObjectStorageAuthority.TryTakeMigrationMutexAsync(lockDb, ct).ConfigureAwait(false))
        {
            throw Busy();
        }

        var context = await ReadContextAsync(scope.ServiceProvider, db, ct).ConfigureAwait(false);
        var done = context.LatestMigration;
        var refusal = ObjectStorageProviderRules.Purge(context);
        if (refusal is { } reason)
        {
            throw new StorageProviderRefusedException(reason.Code(), reason.Detail(done?.Source ?? string.Empty));
        }

        var latestId = await db.ObjectStorageMigrations
            .AsNoTracking()
            .OrderByDescending(m => m.Sequence)
            .Select(m => m.Id)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var sourceName = done!.Source;
        var source = resolver.ResolveByName(sourceName)
            ?? throw new StorageProviderRefusedException(
                ProviderRefusal.PurgeSourceUnknown.Code(), ProviderRefusal.PurgeSourceUnknown.Detail(sourceName));

        if (context.Find(sourceName) is { } sourceDefinition
            && context.ActiveDefinition is { } activeDefinition
            && ObjectStorageIdentityProbe.IsProbeable(sourceDefinition, activeDefinition))
        {
            var active = resolver.ResolveByName(context.ActiveProvider)
                ?? throw new StorageProviderRefusedException(
                    ProviderRefusal.PurgeSourceUnknown.Code(), ProviderRefusal.PurgeSourceUnknown.Detail(context.ActiveProvider));
            if (await ObjectStorageIdentityProbe.SharesStorageAsync(active, source, ct).ConfigureAwait(false))
            {
                throw new StorageProviderRefusedException(
                    ProviderRefusal.SameStorage.Code(), ProviderRefusal.SameStorage.Detail(sourceName));
            }
        }

        var rows = new List<(string Ns, string Key)>();
        await foreach (var (ns, key, _, _) in source.EnumerateAsync(ct: ct).ConfigureAwait(false))
        {
            rows.Add((ns, key));
        }

        long deleted = 0;
        foreach (var (ns, key) in rows)
        {
            if (await source.DeleteAsync(ns, key, ct).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var recorded = await ProviderLocationLedger.ReadAsync(lockDb, ct).ConfigureAwait(false);
        var purged = context with { LatestMigration = done with { Purged = true } };
        await ProviderLocationLedger.WriteIfChangedAsync(
            lockDb, recorded, ProviderLocationLedger.Reconciled(purged, recorded, context.Find), now, ct).ConfigureAwait(false);
        await ProviderLocationLedger.UpsertAsync(
            lockDb, ObjectStorageStateCache.PurgedMigrationKey, System.Text.Json.JsonSerializer.Serialize(latestId.ToString()), now, ct)
            .ConfigureAwait(false);
        await lockTx.CommitAsync(ct).ConfigureAwait(false);

        LogBackendPurged(_logger, deleted, sourceName, latestId);

        return deleted;
    }

    public async Task<ObjectStorageMigrationStateDto> AbortMigrationAsync(
        Guid actorUserId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken ct = default)
    {
        _capabilities.Ensure(CapabilitySwitches.HostOperations, caller, "Aborting the object storage migration is refused.");
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var latest = await db.ObjectStorageMigrations
                .AsNoTracking()
                .OrderByDescending(m => m.Sequence)
                .Select(m => new { m.Id, m.SourceBackend, m.TargetBackend })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var aborted = latest is null
                ? 0
                : await MarkAbortedAsync(db, latest.Id, now, ct).ConfigureAwait(false);
            Refuse(aborted == 0 ? ProviderRefusal.NothingToAbort : null, string.Empty);

            db.AuditEntries.Add(AuditWriter.Entity(
                new AuditEntry(
                    actorUserId,
                    AbortAuditAction,
                    "ObjectStorageMigration",
                    latest!.Id,
                    new { Source = latest.SourceBackend, Target = latest.TargetBackend }),
                now));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            await _follower.AnnounceAsync().ConfigureAwait(false);
            _logger.LogWarning(
                "Migration {MigrationId} ({Source} -> {Target}) aborted by user {UserId}.",
                latest.Id, latest.SourceBackend, latest.TargetBackend, actorUserId);
        }

        return await GetMigrationStateAsync(ct).ConfigureAwait(false);
    }

    private static Task<int> MarkAbortedAsync(ReeveDbContext db, Guid migrationId, DateTimeOffset now, CancellationToken ct) =>
        db.ObjectStorageMigrations
            .Where(m => m.Id == migrationId
                     && (m.Status == ObjectStorageMigrationStatus.Pending || m.Status == ObjectStorageMigrationStatus.Copying))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ObjectStorageMigrationStatus.Failed)
                .SetProperty(m => m.Error, AbortError)
                .SetProperty(m => m.CompletedUtc, (DateTimeOffset?)now), ct);

    internal static async Task<BackendHealthProbeResult> ProbeAsync(IObjectStorageProvider provider, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var storage = provider.ForCore(ProbeSubsystem);
            await storage.PutBytesAsync(ProbeKey, ProbePayload, options: null, ct).ConfigureAwait(false);
            var read = await storage.GetBytesAsync(ProbeKey, ct).ConfigureAwait(false);
            if (read is null)
            {
                return new BackendHealthProbeResult(false, "probe write succeeded but read returned null", sw.ElapsedMilliseconds);
            }

            if (!read.AsSpan().SequenceEqual(ProbePayload))
            {
                return new BackendHealthProbeResult(false, "probe read contents did not match payload", sw.ElapsedMilliseconds);
            }

            await storage.DeleteAsync(ProbeKey, ct).ConfigureAwait(false);
            return new BackendHealthProbeResult(true, null, sw.ElapsedMilliseconds);
        }
        catch (ObjectStorageMigrationInProgressException)
        {
            return await ProbeReadAsync(provider, sw, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new BackendHealthProbeResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
    }

    private static async Task<BackendHealthProbeResult> ProbeReadAsync(
        IObjectStorageProvider provider, Stopwatch sw, CancellationToken ct)
    {
        try
        {
            await provider.ForCore(ProbeSubsystem).GetMetadataAsync(ProbeKey, ct).ConfigureAwait(false);
            return new BackendHealthProbeResult(true, null, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new BackendHealthProbeResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Object storage provider '{Provider}' ({Kind}) added.")]
    private static partial void LogProviderAdded(ILogger logger, string? provider, ObjectStorageProviderKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object storage provider '{Provider}' updated.")]
    private static partial void LogProviderUpdated(ILogger logger, string? provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Object storage provider '{Provider}' removed.")]
    private static partial void LogProviderRemoved(ILogger logger, string? provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backend switch initiated: {Source} -> {Target}, migration {MigrationId}.")]
    private static partial void LogBackendSwitchInitiated(ILogger logger, string source, string target, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The run of the object-storage switch {MigrationId} could not be asked for. The switch is saved, and the maintenance step takes it up when the background work starts again; restart the replica that runs it to have that at once.")]
    private static partial void LogRunNotAsked(ILogger logger, Exception exception, Guid migrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} objects from backend '{Backend}' after migration {MigrationId}.")]
    private static partial void LogBackendPurged(ILogger logger, long count, string backend, Guid migrationId);
}

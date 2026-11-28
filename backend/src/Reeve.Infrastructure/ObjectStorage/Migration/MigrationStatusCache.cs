using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class MigrationStatusCache
{
    internal const string DefaultBackendName = "db";

    internal const string RuntimeSettingsCategory = "object_storage";

    internal const string ActiveBackendKey = "active_backend";

    internal const string PurgedMigrationKey = "purged_migration";

    internal const string ConfigKeyPrefix = "config_";

    internal static string ConfigKeyFor(string backendName)
    {
        if (string.IsNullOrEmpty(backendName))
        {
            throw new ArgumentException("backendName must not be null or empty.", nameof(backendName));
        }

        return ConfigKeyPrefix + backendName;
    }

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly object _gate = new();

    private volatile MigrationSnapshot _snapshot = new(
        ActiveBackend: DefaultBackendName,
        IsActive: false,
        CurrentMigrationId: null,
        CurrentMigrationStatus: null);

    private (string ActiveBackend, Guid? MigrationId)? _observedGeneration;

    public MigrationStatusCache(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    }

    public string ActiveBackend => _snapshot.ActiveBackend;

    public bool IsMigrationActive => _snapshot.IsActive;

    public Guid? CurrentMigrationId => _snapshot.CurrentMigrationId;

    public string? CurrentMigrationStatus => _snapshot.CurrentMigrationStatus;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var activeBackend = await ReadActiveBackendAsync(db, ct).ConfigureAwait(false);

        var latest = await db.ObjectStorageMigrations
            .AsNoTracking()
            .OrderByDescending(m => m.Sequence)
            .Select(m => new { m.Id, m.Status })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var snapshot = latest is null
            ? new MigrationSnapshot(activeBackend, IsActive: false, CurrentMigrationId: null, CurrentMigrationStatus: null)
            : new MigrationSnapshot(
                ActiveBackend: activeBackend,
                IsActive: ObjectStorageMigrationStatus.IsNonTerminal(latest.Status),
                CurrentMigrationId: latest.Id,
                CurrentMigrationStatus: latest.Status);

        lock (_gate)
        {
            _snapshot = snapshot;
        }
    }

    public void UpdateMigrationStatus(Guid migrationId, string status, string? activeBackend = null)
    {
        if (string.IsNullOrEmpty(status))
        {
            throw new ArgumentException("status must not be null or empty.", nameof(status));
        }

        lock (_gate)
        {
            var newActive = activeBackend ?? _snapshot.ActiveBackend;
            _snapshot = new MigrationSnapshot(
                ActiveBackend: newActive,
                IsActive: ObjectStorageMigrationStatus.IsNonTerminal(status),
                CurrentMigrationId: migrationId,
                CurrentMigrationStatus: status);
        }
    }

    public void UpdateActiveBackend(string backendName)
    {
        if (string.IsNullOrEmpty(backendName))
        {
            throw new ArgumentException("backendName must not be null or empty.", nameof(backendName));
        }

        lock (_gate)
        {
            _snapshot = _snapshot with { ActiveBackend = backendName };
        }
    }

    public void Observe(ObjectStorageAuthorityState state, Action onGenerationChange)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(onGenerationChange);

        lock (_gate)
        {
            var generation = (state.ActiveBackend, state.MigrationId);
            if (_observedGeneration != generation)
            {
                onGenerationChange();
                _observedGeneration = generation;
            }

            _snapshot = new MigrationSnapshot(
                ActiveBackend: state.ActiveBackend,
                IsActive: state.IsMigrationActive,
                CurrentMigrationId: state.MigrationId,
                CurrentMigrationStatus: state.MigrationStatus);
        }
    }

    private static async Task<string> ReadActiveBackendAsync(ReeveDbContext db, CancellationToken ct)
    {
        var row = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == RuntimeSettingsCategory && r.Key == ActiveBackendKey)
            .Select(r => r.Value)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(row))
        {
            return DefaultBackendName;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(row);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? doc.RootElement.GetString() ?? DefaultBackendName
                : DefaultBackendName;
        }
        catch (System.Text.Json.JsonException)
        {
            return DefaultBackendName;
        }
    }

    private sealed record MigrationSnapshot(
        string ActiveBackend,
        bool IsActive,
        Guid? CurrentMigrationId,
        string? CurrentMigrationStatus);
}

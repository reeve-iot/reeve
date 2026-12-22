using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed record ObjectStorageState(string ActiveBackend, Guid? SwitchId, string? SwitchStatus)
{
    public bool SwitchOpen => SwitchStatus is not null && ObjectStorageMigrationStatus.IsNonTerminal(SwitchStatus);
}

internal sealed class ObjectStorageStateCache
{
    internal const string DefaultBackendName = "db";

    internal const string RuntimeSettingsCategory = "object_storage";

    internal const string ActiveBackendKey = "active_backend";

    internal const string PurgedMigrationKey = "purged_migration";

    private readonly Func<CancellationToken, Task<ObjectStorageState>> _read;
    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly Lock _gate = new();
    private volatile ObjectStorageState? _state;
    private Task<ObjectStorageState>? _firstLoad;

    public ObjectStorageStateCache(IServiceScopeFactory scopeFactory, BackendCapReader capReader)
        : this(ct => ReadAsync(scopeFactory, capReader, ct))
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(capReader);
    }

    internal ObjectStorageStateCache(Func<CancellationToken, Task<ObjectStorageState>> read)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
    }

    public async ValueTask<ObjectStorageState> GetAsync(CancellationToken ct) =>
        _state ?? await FirstLoad().WaitAsync(ct).ConfigureAwait(false);

    public ObjectStorageState Get() => _state ?? FirstLoad().GetAwaiter().GetResult();

    public async Task<ObjectStorageState> ReloadAsync(CancellationToken ct)
    {
        await _reading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _read(ct).ConfigureAwait(false);
            _state = state;
            return state;
        }
        finally
        {
            _reading.Release();
        }
    }

    private Task<ObjectStorageState> FirstLoad()
    {
        lock (_gate)
        {
            if (_firstLoad is null or { IsFaulted: true } or { IsCanceled: true })
            {
                _firstLoad = Task.Run(() => ReloadAsync(CancellationToken.None));
            }

            return _firstLoad;
        }
    }

    private static async Task<ObjectStorageState> ReadAsync(
        IServiceScopeFactory scopeFactory, BackendCapReader capReader, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var state = await ObjectStorageAuthority
            .ReadAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), ct)
            .ConfigureAwait(false);
        capReader.Invalidate();
        return state;
    }
}

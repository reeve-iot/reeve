using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageMigrationHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MigrationStatusCache _statusCache;
    private readonly ObjectStorageMigrationJob _job;
    private readonly ILogger<ObjectStorageMigrationHostedService> _logger;
    private readonly IClusterBus _clusterBus;
    private IDisposable? _triggerSubscription;
    private readonly SemaphoreSlim _trigger = new(initialCount: 0, maxCount: 1);

    private string? _lastActiveBackend;

    private Guid? _lastMigrationId;

    private (DateTimeOffset? UpdatedUtc, long? HighestMigrationSequence)? _lastStateVersion;
    private bool _hasStateVersion;

    internal Action? OnFullPeekForTests { get; set; }
    internal Action? OnPollTickForTests { get; set; }
    internal Func<CancellationToken, Task>? PollTickForTests { get; set; }

    public ObjectStorageMigrationHostedService(
        IServiceScopeFactory scopeFactory,
        MigrationStatusCache statusCache,
        ObjectStorageMigrationJob job,
        ILogger<ObjectStorageMigrationHostedService> logger,
        IClusterBus clusterBus)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _statusCache = statusCache ?? throw new ArgumentNullException(nameof(statusCache));
        _job = job ?? throw new ArgumentNullException(nameof(job));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clusterBus = clusterBus ?? throw new ArgumentNullException(nameof(clusterBus));
    }

    public void Trigger()
    {
        SignalLocalTrigger();
        _ = PublishTriggerAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ObjectStorageMigrationHostedService starting.");
        _triggerSubscription = _clusterBus.Subscribe<ClusterSignal>(
            ClusterChannels.ObjectStorageMigrationTriggered,
            (_, _) => { SignalLocalTrigger(); return Task.CompletedTask; });

        try
        {
            await (PollTickForTests?.Invoke(stoppingToken) ?? RunPollTickAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Object-storage migration startup tick was cancelled; the next poll will retry.");
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Object-storage migration startup tick failed; the next poll will retry.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _trigger.WaitAsync(TimeSpan.FromSeconds(60), stoppingToken).ConfigureAwait(false);
                await (PollTickForTests?.Invoke(stoppingToken) ?? RunPollTickAsync(stoppingToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ObjectStorageMigrationHostedService loop iteration failed.");
            }
        }

        _logger.LogInformation("ObjectStorageMigrationHostedService stopping.");
        _triggerSubscription?.Dispose();
        _triggerSubscription = null;
    }

    private void SignalLocalTrigger()
    {
        _job.Trigger();
        if (_trigger.CurrentCount == 0)
            _trigger.Release();
    }

    private async Task PublishTriggerAsync()
    {
        try
        {
            await _clusterBus.PublishAsync(
                ClusterChannels.ObjectStorageMigrationTriggered,
                new ClusterSignal(),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Object-storage migration trigger fan-out failed; the owner's poll will recover.");
        }
    }

    internal async Task RunPollTickAsync(CancellationToken ct)
    {
        OnPollTickForTests?.Invoke();
        try
        {
            var stateVersion = await ReadStateVersionAsync(ct).ConfigureAwait(false);
            if (!_hasStateVersion || stateVersion != _lastStateVersion)
            {
                OnFullPeekForTests?.Invoke();
                var (peekedActiveBackend, peekedMigrationId) = await PeekActiveStateAsync(ct).ConfigureAwait(false);
                if (_lastActiveBackend is null)
                {
                    _lastActiveBackend = peekedActiveBackend;
                    _lastMigrationId = peekedMigrationId;
                }
                else if (!string.Equals(_lastActiveBackend, peekedActiveBackend, StringComparison.Ordinal)
                         || _lastMigrationId != peekedMigrationId)
                {
                    _lastActiveBackend = peekedActiveBackend;
                    _lastMigrationId = peekedMigrationId;
                    InvalidateBackendCaps();
                }

                _lastStateVersion = stateVersion;
                _hasStateVersion = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to peek object-storage active state on poll tick.");
        }

        try
        {
            await _statusCache.RefreshAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh MigrationStatusCache on poll tick.");
        }
    }

    private async Task<(DateTimeOffset? UpdatedUtc, long? HighestMigrationSequence)> ReadStateVersionAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var version = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                     && r.Key == MigrationStatusCache.ActiveBackendKey)
            .Select(r => new
            {
                UpdatedUtc = (DateTimeOffset?)r.UpdatedUtc,
                HighestMigrationSequence = db.ObjectStorageMigrations
                    .Select(m => (long?)m.Sequence)
                    .Max(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return (version?.UpdatedUtc, version?.HighestMigrationSequence);
    }

    private async Task<(string ActiveBackend, Guid? LatestMigrationId)> PeekActiveStateAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var latestMigrationId = await db.ObjectStorageMigrations
            .AsNoTracking()
            .OrderByDescending(m => m.Sequence)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var activeRaw = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == MigrationStatusCache.RuntimeSettingsCategory
                     && r.Key == MigrationStatusCache.ActiveBackendKey)
            .Select(r => r.Value)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return (ParseActiveBackend(activeRaw), latestMigrationId);
    }

    private static string ParseActiveBackend(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return MigrationStatusCache.DefaultBackendName;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? MigrationStatusCache.DefaultBackendName
                : MigrationStatusCache.DefaultBackendName;
        }
        catch (JsonException)
        {
            return MigrationStatusCache.DefaultBackendName;
        }
    }

    private void InvalidateBackendCaps()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            scope.ServiceProvider.GetService<BackendCapReader>()?.Invalidate();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to invalidate object-storage config readers on active-backend change.");
        }
    }
}

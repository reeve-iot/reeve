using System.Collections.Concurrent;
using Reeve.Application.Devices;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Plugins;

internal sealed class SourceHealthLedger(DeviceIngestViewCache ingestViewCache, PluginSourceResolutions sources)
{
    private static readonly TimeSpan HealthDedupTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, (ContractSourceHealth Health, DateTimeOffset CachedAtUtc)> _lastKnownHealth = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _offlineSince = new(StringComparer.Ordinal);

    internal int OfflineReportCount => _offlineSince.Count;

    internal async Task<(bool HealthChanged, bool PersistedHealthDiffers)> RecordSourceHealthIfChangedAsync(
        IPluginDeviceRuntimeService runtimeService,
        string deviceSourceId,
        PluginDeviceRuntimeResolution resolution,
        ContractSourceHealth health,
        DateTimeOffset now,
        Action<Func<CancellationToken, Task>> deferPush,
        CancellationToken cancellationToken)
    {
        var persistedView = await ingestViewCache.GetAsync(resolution.LogicalDeviceId, cancellationToken);
        var persistedHealth = persistedView?.Sources.FirstOrDefault(source => source.Id == resolution.DeviceSourceId)?.Health;
        var persistedHealthDiffers = ShouldEvictIngestView(persistedHealth, health);
        if (persistedHealth == (Reeve.Domain.Entities.SourceHealth)health
            && _lastKnownHealth.TryGetValue(deviceSourceId, out var last) && last.Health == health)
        {
            if (now - last.CachedAtUtc < HealthDedupTtl)
            {
                return (false, false);
            }

            var rowsAffected = await runtimeService.ReassertSourceHealthAsync(
                resolution.LogicalDeviceId,
                resolution.DeviceSourceId,
                health,
                now,
                cancellationToken);

            _lastKnownHealth[deviceSourceId] = (health, now);

            if (rowsAffected > 0)
            {
                await runtimeService.RecordSourceHealthAsync(
                    resolution.LogicalDeviceId,
                    resolution.DeviceSourceId,
                    health,
                    now,
                    deferPush,
                    cancellationToken);
            }

            return (rowsAffected > 0, persistedHealthDiffers);
        }

        await runtimeService.RecordSourceHealthAsync(
            resolution.LogicalDeviceId,
            resolution.DeviceSourceId,
            health,
            now,
            deferPush,
            cancellationToken);

        _lastKnownHealth[deviceSourceId] = (health, now);
        return (true, persistedHealthDiffers);
    }

    internal static bool ShouldEvictIngestView(Reeve.Domain.Entities.SourceHealth? persistedHealth, ContractSourceHealth reportedHealth) =>
        persistedHealth != (Reeve.Domain.Entities.SourceHealth)reportedHealth;

    internal void ForgetHealth(string deviceSourceId) => _lastKnownHealth.TryRemove(deviceSourceId, out _);

    internal void MarkOffline(string sourceIdentifier, DateTimeOffset now) =>
        _offlineSince.AddOrUpdate(sources.CanonicalSourceKey(sourceIdentifier), now, (_, previous) => previous > now ? previous : now);

    internal void ForgetOffline(string key) => _offlineSince.TryRemove(key, out _);

    internal bool PredatesOfflineReport(string sourceIdentifier, DateTimeOffset capturedAtUtc) =>
        !_offlineSince.IsEmpty && _offlineSince.TryGetValue(sources.CanonicalSourceKey(sourceIdentifier), out var offlineAt) && capturedAtUtc < offlineAt;
}

using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

internal static class ObservationStoreTestWrites
{
    public static async Task<ObservationAppendResult> AppendAsync(this RedisObservationStore store, Guid instanceId, Guid sessionId,
        IReadOnlyList<ObservationEntry> entries, long assignedQ, long shareBytes, CancellationToken ct = default) =>
        await store.AppendAsync(instanceId, sessionId, entries, assignedQ, shareBytes,
            await OpenedNonceAsync(store, instanceId, sessionId, ct), ct);

    public static async Task<ObservationHeartbeatResult> HeartbeatAsync(this RedisObservationStore store, Guid instanceId,
        Guid sessionId, long assignedQ, string? paused, long shareBytes, bool trim = true, CancellationToken ct = default) =>
        await store.HeartbeatAsync(instanceId, sessionId, assignedQ, paused, shareBytes,
            await OpenedNonceAsync(store, instanceId, sessionId, ct), trim, ct);

    public static async Task<string> OpenedNonceAsync(this RedisObservationStore store, Guid instanceId, Guid sessionId,
        CancellationToken ct = default) =>
        (await store.ReadSnapshotAsync(instanceId, ct)).Nonce(sessionId.ToString("N")) ?? "none";
}

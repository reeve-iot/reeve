using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.Devices;

public sealed record CameraStill(byte[] Bytes, DateTimeOffset FetchedAt);

public interface ICameraStills
{
    Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken);

    void Forget(Guid cameraDeviceId);

    void Clear();
}

public sealed class CameraStillCache(IRoomStillSource source, TimeProvider timeProvider, CameraPreviewRequests requests) : ICameraStills
{
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan NoStillFor = TimeSpan.FromMinutes(2);
    public const int MaxEntries = 12;

    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];

    private sealed class Entry(Task<CameraStill?> pending, DateTimeOffset askedAt)
    {
        public Task<CameraStill?> Pending { get; } = pending;

        public DateTimeOffset AskedAt { get; } = askedAt;

        public DateTimeOffset LastUsed { get; set; } = askedAt;
    }

    public void Forget(Guid cameraDeviceId)
    {
        lock (gate)
        {
            entries.Remove(cameraDeviceId);
        }
    }

    public void Clear()
    {
        requests.Clear();
        lock (gate)
        {
            entries.Clear();
        }
    }

    public async Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken)
    {
        Task<CameraStill?> pending;
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            if (!refresh && entries.TryGetValue(cameraDeviceId, out var kept) && IsUsable(kept, now))
            {
                kept.LastUsed = now;
                pending = kept.Pending;
            }
            else
            {
                pending = FetchAsync(cameraDeviceId);
                entries[cameraDeviceId] = new Entry(pending, now);
                Trim();
            }
        }

        return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsUsable(Entry entry, DateTimeOffset now)
    {
        if (!entry.Pending.IsCompleted)
        {
            return true;
        }

        if (!entry.Pending.IsCompletedSuccessfully)
        {
            return false;
        }

        var age = now - entry.AskedAt;
        return entry.Pending.Result is null ? age < NoStillFor : age < Fresh;
    }

    private async Task<CameraStill?> FetchAsync(Guid cameraDeviceId)
    {
        try
        {
            var bytes = await source.GetAsync(cameraDeviceId, CancellationToken.None).ConfigureAwait(false);
            return bytes is { Length: > 0 } ? new CameraStill(bytes, timeProvider.GetUtcNow()) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private void Trim()
    {
        while (entries.Count > MaxEntries)
        {
            var oldest = entries.MinBy(pair => pair.Value.LastUsed).Key;
            entries.Remove(oldest);
        }
    }
}

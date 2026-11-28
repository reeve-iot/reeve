using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneUnreadyPaths(TimeProvider clock)
{
    public TimeProvider Clock => clock;

    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> gaveUp = new(StringComparer.Ordinal);

    public bool GaveUpRecently(string path) =>
        gaveUp.TryGetValue(path, out var until) && clock.GetUtcNow() < until;

    public void GaveUp(string path) => gaveUp[path] = clock.GetUtcNow() + Cooldown;

    public void Ready(string path) => gaveUp.TryRemove(path, out _);
}

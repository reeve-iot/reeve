using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneHardwareProbeCache(
    IMemoryCache cache,
    ISystemClock clock,
    IHostEnvironment environment)
{
    private const string CacheKey = "media_plane_hardware_probe";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan E2EWindow = TimeSpan.FromMilliseconds(500);

    public async Task<(IReadOnlyList<MediaPlaneHardwareProbeEntry>? Entries, DateTimeOffset ProbedAtUtc)> GetAsync(
        bool refresh,
        Func<CancellationToken, Task<IReadOnlyList<MediaPlaneHardwareProbeEntry>?>> probe,
        CancellationToken cancellationToken)
    {
        if (!refresh && cache.TryGetValue(
            CacheKey, out (IReadOnlyList<MediaPlaneHardwareProbeEntry> Entries, DateTimeOffset At) held))
        {
            return (held.Entries, held.At);
        }

        var probed = await probe(cancellationToken).ConfigureAwait(false);
        if (probed is null)
        {
            return cache.TryGetValue(CacheKey, out held) ? (held.Entries, held.At) : (null, clock.UtcNow);
        }

        var now = clock.UtcNow;
        cache.Set(
            CacheKey,
            (probed, now),
            environment.IsEnvironment("E2E") ? E2EWindow : Window);

        return (probed, now);
    }
}

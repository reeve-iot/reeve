using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneAddRefusals(TimeProvider clock)
{
    internal static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(15);

    private sealed record Refusal(string Fingerprint, DateTimeOffset Until, TimeSpan Pause);

    private readonly ConcurrentDictionary<string, Refusal> refusals = new(StringComparer.Ordinal);

    public bool IsPaused(string path, string fingerprint) =>
        refusals.TryGetValue(path, out var refusal)
        && string.Equals(refusal.Fingerprint, fingerprint, StringComparison.Ordinal)
        && clock.GetUtcNow() < refusal.Until;

    public TimeSpan Refused(string path, string fingerprint)
    {
        var now = clock.GetUtcNow();
        var refusal = refusals.AddOrUpdate(
            path,
            _ => new Refusal(fingerprint, now + FirstPause, FirstPause),
            (_, previous) =>
            {
                if (!string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return new Refusal(fingerprint, now + FirstPause, FirstPause);
                }

                if (now < previous.Until)
                {
                    return previous;
                }

                var pause = TimeSpan.FromTicks(Math.Min(previous.Pause.Ticks * 2, LongestPause.Ticks));
                return new Refusal(fingerprint, now + pause, pause);
            });

        return refusal.Pause;
    }

    public void Accepted(string path) => refusals.TryRemove(path, out _);
}

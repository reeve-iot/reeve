using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Authentication;

public sealed class SessionSlideThrottle(IMemoryCache cache, IOptions<RedisOptions> options)
{
    [SingleNodeState("Per-replica memory of when each session's next TTL slide is due; never consulted to accept or refuse a request. A replica that has not seen the session, or has evicted it, slides once more — one extra EXPIRE pair and cookie re-issue, which is harmless.")]
    private readonly IMemoryCache cache = cache;

    private readonly TimeSpan interval = TimeSpan.FromMinutes(options.Value.SessionSlideIntervalMinutes);

    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);

    public bool IsDue(string sessionId, DateTimeOffset now) =>
        !cache.TryGetValue(new SlideKey(sessionId), out DateTimeOffset dueAt) || now >= dueAt;

    public void MarkSlid(string sessionId, DateTimeOffset now) =>
        cache.Set(new SlideKey(sessionId), now + interval, interval);

    public void Defer(string sessionId, DateTimeOffset now) =>
        cache.Set(new SlideKey(sessionId), now + Retry, Retry);

    private readonly record struct SlideKey(string SessionId);
}

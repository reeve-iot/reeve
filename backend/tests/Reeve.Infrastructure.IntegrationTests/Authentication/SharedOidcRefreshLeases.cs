using System.Collections.Concurrent;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

internal sealed class SharedOidcRefreshLeases
{
    private readonly ConcurrentDictionary<string, (string Holder, DateTimeOffset Expires)> rows = new();

    public OidcRefreshLeaseOutcome Take(string sessionId, string holder, TimeSpan ttl)
    {
        lock (rows)
        {
            var now = DateTimeOffset.UtcNow;
            if (rows.TryGetValue(sessionId, out var row) && row.Expires > now && row.Holder != holder)
            {
                return OidcRefreshLeaseOutcome.Held;
            }

            rows[sessionId] = (holder, now + ttl);
            return OidcRefreshLeaseOutcome.Taken;
        }
    }

    public void Release(string sessionId, string holder)
    {
        lock (rows)
        {
            if (rows.TryGetValue(sessionId, out var row) && row.Holder == holder)
            {
                rows.TryRemove(sessionId, out _);
            }
        }
    }

    public bool IsHeld(string sessionId)
    {
        lock (rows)
        {
            return rows.TryGetValue(sessionId, out var row) && row.Expires > DateTimeOffset.UtcNow;
        }
    }

    public ReplicaLease Replica() => new(this);

    internal sealed class ReplicaLease(SharedOidcRefreshLeases table) : IOidcRefreshLease
    {
        private bool failNextTakeAfterLanding;

        public Task<OidcRefreshLeaseOutcome> TryTakeAsync(string sessionId, string holder, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            var outcome = table.Take(sessionId, holder, ttl);
            if (failNextTakeAfterLanding)
            {
                failNextTakeAfterLanding = false;
                throw new TimeoutException("The take's reply was lost.");
            }

            return Task.FromResult(outcome);
        }

        public Task ReleaseAsync(string sessionId, string holder, CancellationToken cancellationToken = default)
        {
            table.Release(sessionId, holder);
            return Task.CompletedTask;
        }

        public void LoseTheReplyOfTheNextTake() => failNextTakeAfterLanding = true;
    }
}

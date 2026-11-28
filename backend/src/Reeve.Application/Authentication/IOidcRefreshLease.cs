namespace Reeve.Application.Authentication;

public enum OidcRefreshLeaseOutcome
{
    Refused = 0,

    Held,

    Taken,
}

public interface IOidcRefreshLease
{
    Task<OidcRefreshLeaseOutcome> TryTakeAsync(string sessionId, string holder, TimeSpan ttl, CancellationToken cancellationToken = default);

    Task ReleaseAsync(string sessionId, string holder, CancellationToken cancellationToken = default);
}

namespace Reeve.Contracts.Devices;

/// <summary>Body of <c>POST api/devices/sources/{sourceId}/rediscover</c>; every field is optional.</summary>
public sealed record RediscoverRequest(bool Interview = false, bool IncludeHistory = false);

/// <summary>One re-discovery job. <c>State</c> is queued, running, applied, unchanged or failed; <c>Reason</c> names a
/// failure (or the last retry cause while open); <c>Revalidation</c> is pending or done once a model event exists.</summary>
public sealed record RediscoveryJobResponse(Guid Id, Guid SourceId, string State, string? Reason, Guid? ModelEventId,
    string? Revalidation, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, DateTimeOffset? DeadlineUtc);

public static class RediscoveryRevalidationStates
{
    public const string Pending = "pending";
    public const string Done = "done";
}

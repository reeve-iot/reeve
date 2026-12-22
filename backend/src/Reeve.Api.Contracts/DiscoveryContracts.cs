namespace Reeve.Contracts;

public sealed record DiscoveryCandidateResponse(
    Guid Id,
    string Type,
    string Identifier,
    string? SuggestedPluginTypeId,
    string MetadataJson,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? DismissedAtUtc,
    IReadOnlyDictionary<string, string>? PrefillConfig = null);

public sealed record DiscoveryScanResponse(DateTimeOffset CompletedAtUtc, int CandidatesSeen);

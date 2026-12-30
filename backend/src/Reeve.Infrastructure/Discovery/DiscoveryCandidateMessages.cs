using Orleans;

namespace Reeve.Infrastructure.Discovery;

[GenerateSerializer, Immutable, Alias("reeve.discovery.DeviceSighting")]
public sealed record DeviceSighting(
    [property: Id(0)] string Type,
    [property: Id(1)] string Identifier,
    [property: Id(2)] string? SuggestedPluginTypeId,
    [property: Id(3)] string MetadataJson);

[GenerateSerializer, Immutable, Alias("reeve.discovery.SightingsOutcome")]
public sealed record SightingsOutcome(
    [property: Id(0)] int NotSaved,
    [property: Id(1)] string? FirstFailure);

[GenerateSerializer, Immutable, Alias("reeve.discovery.HeldCandidate")]
public sealed record HeldCandidate(
    [property: Id(0)] Guid Id,
    [property: Id(1)] string Type,
    [property: Id(2)] string Identifier,
    [property: Id(3)] string? SuggestedPluginTypeId,
    [property: Id(4)] string MetadataJson,
    [property: Id(5)] DateTimeOffset FirstSeenUtc,
    [property: Id(6)] DateTimeOffset LastSeenUtc,
    [property: Id(7)] DateTimeOffset ExpiresAtUtc,
    [property: Id(8)] DateTimeOffset? DismissedAtUtc);

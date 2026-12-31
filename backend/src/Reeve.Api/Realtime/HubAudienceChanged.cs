namespace Reeve.Api.Realtime;

public sealed record HubAudienceChanged(
    string ReplicaId,
    DateTimeOffset StartedAt,
    string Hub,
    long Revision,
    bool HasClients,
    DateTimeOffset HeardByStartedAt);

public sealed record HubAudienceHeard;

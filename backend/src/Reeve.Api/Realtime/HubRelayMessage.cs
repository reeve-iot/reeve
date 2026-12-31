using System.Text.Json;

namespace Reeve.Api.Realtime;

public enum HubRelayScope
{
    All,
    Groups,
    Users,
}

public sealed record HubRelayMessage(
    string Hub,
    HubRelayScope Scope,
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> ExcludedConnectionIds,
    string Method,
    IReadOnlyList<JsonElement> Arguments,
    string? SenderReplicaId = null,
    DateTimeOffset? SenderStartedAt = null)
{
    public ReplicaProcess? Sender() =>
        SenderReplicaId is { } replicaId && SenderStartedAt is { } startedAt ? new ReplicaProcess(replicaId, startedAt) : null;
}

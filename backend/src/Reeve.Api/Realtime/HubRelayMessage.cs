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
    IReadOnlyList<JsonElement> Arguments);

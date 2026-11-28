namespace Reeve.PluginAbstractions.Discovery;

/// <summary>A device candidate discovered by a discovery provider. <c>Identifier</c> is the deduplication
/// key within a given <c>Type</c> and must stay stable across rediscoveries. <c>Metadata</c> holds JSON-shaped values only:
/// a string, a boolean, a number, null or a JsonElement.</summary>
public sealed record DiscoveredCandidate(
    string Type,
    string Identifier,
    string? SuggestedPluginTypeId,
    IReadOnlyDictionary<string, object?> Metadata);

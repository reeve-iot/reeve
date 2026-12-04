using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class DiscoveryTargets
{
    public const string Discover = "plugin.discovery.discover";
}

public sealed record CandidateWire(string Type, string Identifier, string? SuggestedPluginTypeId, IReadOnlyDictionary<string, JsonElement> Metadata);

public sealed record Candidates(IReadOnlyList<CandidateWire> Items);

namespace Reeve.PluginAbstractions.Discovery;

/// <summary>A discovery matcher declared by a plugin manifest, telling the framework which discovered
/// candidates this plugin is best suited to configure.</summary>
public sealed record PluginDiscoveryMatcher(
    string? Type,
    IReadOnlyDictionary<string, string> Criteria,
    IReadOnlyDictionary<string, string>? Prefill = null);

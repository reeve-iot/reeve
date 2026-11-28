namespace Reeve.PluginAbstractions;

/// <summary>No running instance of the requested plugin type exposes a peer-call handler.</summary>
public sealed class PeerPluginNotAvailableException(string pluginTypeId, string? detail = null)
    : Exception($"No peer-callable instance of plugin '{pluginTypeId}'.{(detail is null ? "" : " " + detail)}")
{
    public string PluginTypeId { get; } = pluginTypeId;
}

/// <summary>More than one running instance of the plugin type exposes a handler and no instanceId was
/// supplied to disambiguate.</summary>
public sealed class PeerPluginAmbiguousException(string pluginTypeId, int matchCount)
    : Exception($"{matchCount} running instances of plugin '{pluginTypeId}' expose a handler; pass an instanceId.")
{
    public string PluginTypeId { get; } = pluginTypeId;
    public int MatchCount { get; } = matchCount;
}

/// <summary>The peer call could not be completed (call-depth limit exceeded, or the peer handler failed).
/// Deliberately never carries the producer's internal exception text/stack.</summary>
public sealed class PeerInvokeException(string message) : Exception(message);

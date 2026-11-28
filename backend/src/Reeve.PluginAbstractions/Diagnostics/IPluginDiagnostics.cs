namespace Reeve.PluginAbstractions.Diagnostics;

/// <summary>Optional interface a plugin implements to contribute plugin-specific data to the diagnostics
/// archive under <c>pluginCustomData</c>. Enforced with a 3-second timeout and exception isolation; any Key/Token/Secret/Password-suffixed value is redacted before serialisation.</summary>
public interface IPluginDiagnostics
{
    /// <summary>Collects a snapshot of plugin-specific diagnostic data. <paramref name="ct"/> is linked to
    /// the timeout budget; cooperative plugins should respect it. Keys matching the redaction heuristic are replaced before the archive is written.
    /// Values are JSON-shaped: a string, a boolean, a number, null or a JsonElement.</summary>
    Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct);
}

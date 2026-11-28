namespace Reeve.PluginAbstractions;

/// <summary>Thrown when a plugin names a host outside its granted network allowlist. Unlike the SSRF block,
/// this fires at REQUEST time, before any DNS or connect.</summary>
public sealed class PluginEgressNotAllowedException(string host)
    : Exception($"Plugin egress to host '{host}' is not on the granted network allowlist.")
{
    /// <summary>The requested host that was not admitted by the plugin's granted <see cref="PluginHostScope"/>.</summary>
    public string Host { get; } = host;
}

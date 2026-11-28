namespace Reeve.PluginAbstractions;

/// <summary>Options for <see cref="IScriptHostServices.CreateHttpClient"/>; the default instance yields a
/// framework-pooled, SSRF-guarded client.</summary>
public sealed record ScriptHttpClientOptions
{
    /// <summary>Total per-request timeout; <c>null</c> leaves the factory default in place.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Whether to route egress through the SSRF guard. Defaults to <c>true</c> — script egress is
    /// guarded unless the author explicitly opts out.</summary>
    public bool GuardEgress { get; init; } = true;
}

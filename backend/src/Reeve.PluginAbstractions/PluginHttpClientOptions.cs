namespace Reeve.PluginAbstractions;

/// <summary>Options for <see cref="IHttpEgress.CreateHttpClient"/>. All members are optional. The host reads only
/// <see cref="Timeout"/> and <see cref="TrustedCertificates"/>: whatever the options say, every request the vended client
/// sends runs through the host's egress pipeline (the SSRF address guard, the plugin's granted hosts and the operator's
/// allowlist, and the plugin call log), and every redirect hop is checked again.</summary>
public sealed record PluginHttpClientOptions
{
    /// <summary>Total per-request timeout. <c>null</c> leaves the <see cref="System.Net.Http.HttpClient"/> default (100 s)
    /// in place.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Per-host TLS certificate pins (key = host, case-insensitive). A pinned host accepts ONLY a
    /// leaf certificate whose SHA-256 thumbprint is listed — ignoring chain trust, so a plugin can trust a LAN device's self-signed/private-CA cert. Unpinned hosts keep normal validation.</summary>
    public IReadOnlyDictionary<string, PluginTrustedCertificate>? TrustedCertificates { get; init; }
}

/// <summary>The certificate(s) a plugin trusts for one host. Pinning by SHA-256 thumbprint is the secure,
/// unambiguous form: the plugin learns the device's cert (e.g. during pairing) and pins it, trusting the LAN endpoint without disabling validation.</summary>
public sealed record PluginTrustedCertificate
{
    /// <summary>SHA-256 thumbprints of the leaf certificate(s) to trust for this host (hex-encoded; <c>':'</c>,
    /// <c>'-'</c>, spaces and case ignored). Trusted iff the presented leaf's thumbprint matches one of these.</summary>
    public IReadOnlyList<string> Sha256Thumbprints { get; init; } = Array.Empty<string>();
}

/// <summary>Well-known, plugin-agnostic HTTP client names registered by the framework.</summary>
public static class PluginHttpClientNames
{
    /// <summary>The framework's SSRF-guarded HTTP client, which a C# script block's client uses unless its
    /// <see cref="ScriptHttpClientOptions.GuardEgress"/> is <c>false</c>. A plugin's vended client is guarded whatever its
    /// options say.</summary>
    public const string GuardedEgress = "plugin-egress-guarded";
}

namespace Reeve.PluginAbstractions;

/// <summary>Per-request options a plugin sets on <see cref="System.Net.Http.HttpRequestMessage.Options"/> for the
/// host's egress pipeline. Each needs a host at least as new as the SDK that shipped it.</summary>
public static class PluginHttpRequestOptions
{
    /// <summary>Recorded in place of the path in the host's call log and traces, e.g. <c>/api/webhooks/{id}/{token}</c>;
    /// unset, the host records only a fingerprint, since any segment may be a credential. Never put a secret in it.</summary>
    public static readonly HttpRequestOptionsKey<string> PathTemplate = new("Reeve.PluginHttp.PathTemplate");
}

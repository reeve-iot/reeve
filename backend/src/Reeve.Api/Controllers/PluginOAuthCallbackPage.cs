using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Reeve.Api.Controllers;

internal sealed record PluginOAuthCallbackPage(string Html, string ContentSecurityPolicy)
{
    public const string ChannelName = "reeve-oauth";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static PluginOAuthCallbackPage Success(string flowId, string stepId)
    {
        var payload = JsonSerializer.Serialize(new { type = "oauth-complete", flowId, stepId }, JsonOpts);
        return Render("OAuth complete", "<p>Authorisation complete. You can close this window.</p>", payload);
    }

    public static PluginOAuthCallbackPage Failure(string error, string? description, string? flowId, string? stepId)
    {
        var body = $"<p>Authorisation failed: {HtmlEncoder.Default.Encode(error)}.</p><p>{HtmlEncoder.Default.Encode(description ?? string.Empty)}</p>";
        if (flowId is null || stepId is null)
            return new PluginOAuthCallbackPage(Document("OAuth error", body, script: null), "default-src 'none'");
        var payload = JsonSerializer.Serialize(new { type = "oauth-error", flowId, stepId }, JsonOpts);
        return Render("OAuth error", body, payload);
    }

    private static PluginOAuthCallbackPage Render(string title, string body, string payload)
    {
        var script = $"var m = {payload}; try {{ window.opener && window.opener.postMessage(m, window.location.origin); }} catch (e) {{}} try {{ var c = new BroadcastChannel(\"{ChannelName}\"); c.postMessage(m); c.close(); }} catch (e) {{}} window.close();";
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        return new PluginOAuthCallbackPage(Document(title, body, script), $"default-src 'none'; script-src 'sha256-{hash}'");
    }

    private static string Document(string title, string body, string? script)
        => $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{title}</title></head><body>{body}{(script is null ? string.Empty : $"<script>{script}</script>")}</body></html>";
}

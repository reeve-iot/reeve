namespace Reeve.PluginAbstractions;

/// <summary>A plugin kind handling inbound HTTP at a host-prefixed path, gated by a permission grant. The handler
/// sees only the marshaled request — never the raw <c>HttpContext</c>, credential headers or another route.</summary>
public interface IHttpEndpointPlugin : IReevePlugin
{
    /// <summary>Handle one inbound request. A handler that throws or traps yields a 500; the route bridge never
    /// leaks the exception to the client.</summary>
    Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct);
}

/// <summary>The marshaled inbound request. <c>Path</c> is relative to the host prefix, and <c>Headers</c> carries
/// ONLY an allow-list: the caller's credential headers are stripped and never reach the plugin.</summary>
public sealed record HttpEndpointRequest(
    string Method, string Path, string? Query,
    IReadOnlyDictionary<string, string> Headers, string? Body);

/// <summary>The response an <see cref="IHttpEndpointPlugin"/> returns; an empty body means no body. Only content and
/// caching headers reach the client (<c>Content-Type</c>, <c>Content-Language</c>, <c>Content-Disposition</c>,
/// <c>Cache-Control</c>, <c>Pragma</c>, <c>Expires</c>, <c>ETag</c>, <c>Last-Modified</c>, <c>Vary</c>, <c>Age</c>,
/// <c>Retry-After</c>); any other header is dropped, and the response is served under a sandboxing content security
/// policy, so a served page never runs script.</summary>
public sealed record HttpEndpointResponse(
    int Status, IReadOnlyDictionary<string, string> Headers, string? Body);

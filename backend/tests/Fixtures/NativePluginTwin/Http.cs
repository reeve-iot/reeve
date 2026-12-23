using Reeve.PluginAbstractions;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : IHttpEndpointPlugin
{
    public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct) =>
        request.Path == "/broken"
            ? throw new InvalidOperationException("The page is broken.")
            : Task.FromResult(new HttpEndpointResponse(200, new Dictionary<string, string> { ["x-method"] = request.Method }, request.Body));
}

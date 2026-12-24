using Reeve.PluginAbstractions;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : IHttpEndpointPlugin
{
    public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct)
    {
        if (request.Path == "/broken")
        {
            throw new InvalidOperationException("The page is broken.");
        }

        if (request.Path.StartsWith("/storage/", StringComparison.Ordinal))
        {
            return RelayAsync(request.Path[1..], "{}", ct);
        }

        return request.Path.StartsWith("/host/", StringComparison.Ordinal)
            ? RelayAsync(request.Path["/host/".Length..], request.Body!, ct)
            : Task.FromResult(new HttpEndpointResponse(200, new Dictionary<string, string> { ["x-method"] = request.Method }, request.Body));
    }
}

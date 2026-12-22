using Microsoft.AspNetCore.Http;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.ClusterHost;

public sealed class OpenWebSocketTracking(RequestDelegate next, ClusterConnections connections)
{
    public async Task InvokeAsync(HttpContext context)
    {
        using var tracked = context.WebSockets.IsWebSocketRequest ? connections.Track(context) : null;
        await next(context);
    }
}

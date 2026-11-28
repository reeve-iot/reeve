using Microsoft.AspNetCore.Http;
using Reeve.Application.Bootstrap;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.ClusterHost;

public sealed class SafeModeFenceMiddleware(RequestDelegate next, ISafeModeState safeMode)
{
    private const string NotServing = "replica_not_serving";
    private const string Detail = "This replica is in safe mode and takes no traffic; nothing ran. Retry.";

    public Task InvokeAsync(HttpContext context)
    {
        if (!safeMode.IsActive || context.GetEndpoint()?.Metadata.GetMetadata<AllowWhenFencedAttribute>() is not null)
        {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
        return ReeveClusterErrorWriter.WriteAsync(
            context, new ClusterHttpError(StatusCodes.Status503ServiceUnavailable, NotServing, Detail));
    }
}

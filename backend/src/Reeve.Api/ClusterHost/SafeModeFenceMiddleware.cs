using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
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
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = ReasonPhrases.GetReasonPhrase(StatusCodes.Status503ServiceUnavailable),
            Detail = Detail,
            Instance = context.Request.Path,
            Extensions = { ["traceId"] = context.TraceIdentifier, ["errorCode"] = NotServing },
        };
        return context.Response.WriteAsJsonAsync(
            problem, options: null, contentType: "application/problem+json", cancellationToken: context.RequestAborted);
    }
}

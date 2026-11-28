using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.ClusterHost;

internal static class ReeveClusterErrorWriter
{
    public static async Task WriteAsync(HttpContext context, ClusterHttpError error)
    {
        var problem = new ProblemDetails
        {
            Status = error.StatusCode,
            Title = ReasonPhrases.GetReasonPhrase(error.StatusCode),
            Detail = error.Detail,
            Instance = context.Request.Path,
        };
        foreach (var (key, value) in error.Extensions)
        {
            problem.Extensions[key] = value;
        }
        problem.Extensions["traceId"] = context.TraceIdentifier;
        problem.Extensions["errorCode"] = error.ErrorCode;

        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(problem, options: null,
            contentType: "application/problem+json", cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }
}

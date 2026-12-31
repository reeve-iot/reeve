using Microsoft.AspNetCore.Mvc;

namespace Reeve.Api.Http;

internal static class ProblemDetailsRequestContext
{
    public static ProblemDetails WithRequestContext(this ProblemDetails problem, HttpContext httpContext)
    {
        problem.Instance ??= httpContext.Request.Path;
        problem.Extensions.TryAdd("traceId", httpContext.TraceIdentifier);
        return problem;
    }
}

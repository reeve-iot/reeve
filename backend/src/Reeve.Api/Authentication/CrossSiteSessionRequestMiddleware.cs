using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Common;
using Reeve.Contracts;

namespace Reeve.Api.Authentication;

public sealed class CrossSiteSessionRequestMiddleware(
    RequestDelegate next,
    IEnumerable<string> allowedOrigins,
    ILogger<CrossSiteSessionRequestMiddleware> logger)
{
    public const string ErrorCode = "cross_site_request_refused";

    private const string FetchSiteHeader = "Sec-Fetch-Site";

    private const string Detail =
        "A page from another site or port sent this request with your session, so nothing ran. Open Reeve at its own address, or add that page's origin to Cors:AllowedOrigins.";

    private readonly HashSet<string> allowedOrigins = allowedOrigins
        .Select(NormalizeOrigin)
        .Where(origin => origin.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!ChangesStateOrOpensSocket(request) || !UsesSessionCookie(request))
        {
            return next(context);
        }

        var fetchSite = request.Headers[FetchSiteHeader].ToString();
        if (!IsFromAnotherSite(fetchSite))
        {
            return next(context);
        }

        var origin = request.Headers.Origin.ToString();
        if (allowedOrigins.Contains(NormalizeOrigin(origin)))
        {
            return next(context);
        }

        logger.LogWarning(
            "Refused {Method} {Path}: it carried the session cookie from a {FetchSite} page with origin {Origin}, which Cors:AllowedOrigins does not list.",
            LogValue.Safe(request.Method), LogValue.Safe(request.Path.ToString()), LogValue.Safe(fetchSite), LogValue.Safe(origin));

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Forbidden",
            Detail = Detail,
            Instance = request.Path,
        };
        problem.Extensions["errorCode"] = ErrorCode;
        problem.Extensions["traceId"] = context.TraceIdentifier;

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: context.RequestAborted);
    }

    private static bool ChangesStateOrOpensSocket(HttpRequest request) =>
        !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
            || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method))
        || request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);

    private static bool UsesSessionCookie(HttpRequest request) =>
        request.Cookies.ContainsKey(SessionCookieDefaults.CookieName)
        && WorkloadRestAuthenticationDefaults.SelectScheme(request.Headers.Authorization.ToString()) == SessionCookieDefaults.SchemeName;

    private static bool IsFromAnotherSite(string fetchSite) =>
        string.Equals(fetchSite, "same-site", StringComparison.OrdinalIgnoreCase)
        || string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeOrigin(string origin) => origin.Trim().TrimEnd('/');
}

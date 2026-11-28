using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Reeve.Api.Controllers;

/// <summary>Resource filter rejecting requests carrying a Bearer token with 403, so attributed
/// endpoints only accept interactive (cookie-session) callers.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class SessionCookieOnlyAttribute : Attribute, IResourceFilter
{
    private const string BearerPrefix = "Bearer ";

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (CarriesBearer(context.HttpContext.Request))
        {
            context.Result = InteractiveAuthenticationRequired();
        }
    }

    public static bool CarriesBearer(HttpRequest request)
    {
        var authHeader = request.Headers.Authorization.FirstOrDefault();
        return authHeader is not null && authHeader.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static ObjectResult InteractiveAuthenticationRequired() =>
        new(new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Detail = "interactive authentication required"
        })
        { StatusCode = StatusCodes.Status403Forbidden };

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

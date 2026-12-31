using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Authentication;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RefusesDeviceFilteredTokenAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RefusesDeviceFilteredTokenSwitchingOnAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var switchesOn = context.ActionArguments.Values.Any(argument =>
            argument is SetEnabledRequest { IsEnabled: true } or SetDebugModeRequest { IsDebugMode: true });
        if (switchesOn && DeviceFilteredTokenAuthoring.Refuses(context.HttpContext.User))
            context.Result = DeviceFilteredTokenAuthoring.Refusal();
    }
}

public static class DeviceFilteredTokenAuthoring
{
    public const string Sentence =
        "A personal access token limited to some devices cannot create, change, switch on or debug automations, "
        + "workflows or helpers, or install blueprints; use a token without a device filter.";

    public static bool Refuses(System.Security.Claims.ClaimsPrincipal principal) =>
        !TokenPrincipalScope.AllowsAllDevices(principal);

    public static ObjectResult Refusal() => new(Problem()) { StatusCode = StatusCodes.Status403Forbidden };

    public static IApplicationBuilder UseDeviceFilteredTokenAuthoringRefusal(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<RefusesDeviceFilteredTokenAttribute>() is not null
                && Refuses(context.User))
            {
                await Results.Problem(Problem()).ExecuteAsync(context);
                return;
            }

            await next(context);
        });

    private static ProblemDetails Problem() =>
        new() { Status = StatusCodes.Status403Forbidden, Detail = Sentence };
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Reeve.Domain.Permissions;

namespace Reeve.Api;

internal static class HealthDetailsAccess
{
    public static bool CarriesCredential(HttpContext context) =>
        context.Request.Headers.ContainsKey("Authorization") || context.Request.Cookies.Count > 0;

    public static async Task<bool> MayViewDetailAsync(HttpContext context)
    {
        if (!CarriesCredential(context))
        {
            return false;
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(HealthDetailsAccess).FullName!);

        try
        {
            var policyProvider = context.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>();
            var policy = await policyProvider.GetPolicyAsync(PermissionCodes.HomeManage);
            if (policy is null)
            {
                logger?.LogWarning("The {Policy} policy is not registered; /health/details answers the status line to everyone.", PermissionCodes.HomeManage);
                return false;
            }

            var evaluator = context.RequestServices.GetRequiredService<IPolicyEvaluator>();
            var authentication = await evaluator.AuthenticateAsync(policy, context);
            var authorization = await evaluator.AuthorizeAsync(policy, authentication, context, resource: null);
            return authorization.Succeeded;
        }
        catch (Exception exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger?.LogWarning("Could not evaluate /health/details access ({ExceptionType}); answering the status line.", exception.GetType().Name);
            return false;
        }
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Api.Controllers;

public abstract class ReeveControllerBase : ControllerBase
{
    private const string GenericForbiddenMessage = "You do not have permission to perform this action.";

    protected bool TryGetCurrentUserId(out Guid userId)
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return Guid.TryParse(value, out userId);
    }

    protected Guid CurrentUserId => TryGetCurrentUserId(out var userId) ? userId : Guid.Empty;

    protected static ProblemDetails CreateProblem(int statusCode, string detail)
    {
        return new ProblemDetails
        {
            Status = statusCode,
            Detail = ScrubParameterSuffix(detail)
        };
    }

    /// <summary>A 400 for a refused device command; a target refusal carries its named code as <c>errorCode</c>.</summary>
    protected static ProblemDetails CreateCommandRefusalProblem(Reeve.Application.Devices.InvalidDeviceCommandException exception)
        => exception.Code is null
            ? CreateProblem(StatusCodes.Status400BadRequest, exception.Message)
            : CreateProblemWithCode(StatusCodes.Status400BadRequest, exception.Code, exception.Message);

    /// <summary>The <c>errorCode</c> of a 502 whose plugin reported the command failed, so a client tells it from a
    /// proxy's bare 502.</summary>
    public const string CommandFailedErrorCode = "device.command.failed";

    /// <summary>200 for a command the plugin took; 502 with the plugin's reason, <see cref="CommandFailedErrorCode"/> and
    /// <c>commandLogId</c> for one it reported Failed, which a client must not read as success.</summary>
    protected ActionResult<DeviceCommandResponse> DeviceCommandResult(DeviceCommandResponse response)
    {
        if (!string.Equals(response.Status, nameof(CommandExecutionStatus.Failed), StringComparison.Ordinal))
        {
            return Ok(response);
        }

        var problem = CreateProblemWithCode(StatusCodes.Status502BadGateway, CommandFailedErrorCode, response.FailureReason is null
            ? "The command was not carried out." : $"The command was not carried out: {response.FailureReason}");
        problem.Extensions["commandLogId"] = response.CommandLogId;
        ApiRequestLogLevel.MarkDeviceOutcome(HttpContext);
        return StatusCode(StatusCodes.Status502BadGateway, problem);
    }

    /// <summary>504 for a device adapter that did not answer in time: a downstream timeout, not a server fault.</summary>
    protected ObjectResult DeviceTimeoutResult(Reeve.Application.Devices.DeviceCommandTimeoutException exception)
    {
        ApiRequestLogLevel.MarkDeviceOutcome(HttpContext);
        return StatusCode(StatusCodes.Status504GatewayTimeout, CreateProblem(StatusCodes.Status504GatewayTimeout, exception.Message));
    }

    private static string ScrubParameterSuffix(string detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return detail;
        }

        const string marker = " (Parameter '";
        var index = detail.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? detail[..index] : detail;
    }

    /// <summary>Generic 403; logs the specific permission detail server-side at Warning so it stays
    /// auditable. Returns <see cref="ObjectResult"/> so <see cref="ActionResult{T}"/> callers can use it directly.</summary>
    protected ObjectResult ForbiddenFromPermission(UnauthorizedAccessException ex)
        => ForbiddenFromPermission((Exception)ex);

    /// <summary>Overload for permission-denial exceptions other than <see cref="UnauthorizedAccessException"/>
    /// (e.g. <c>DashboardAccessDeniedException</c>, <c>WorkflowScriptingPermissionException</c>).</summary>
    protected ObjectResult ForbiddenFromPermission(Exception ex) => ForbiddenFromPermission(ex, HttpContext);

    /// <summary>The generic 403 of <see cref="ForbiddenFromPermission(Exception)"/> for code that runs outside a
    /// controller instance, such as the start of a flow that another replica forwarded.</summary>
    internal static ObjectResult ForbiddenFromPermission(Exception ex, HttpContext httpContext)
    {
        var logger = httpContext.RequestServices
            .GetService(typeof(ILogger<ReeveControllerBase>)) as ILogger<ReeveControllerBase>;
        logger?.LogWarning("auth.permission_denied: {Detail} (path={Path})", ex.Message, LogValue.Safe(httpContext.Request.Path.ToString()));
        return new ObjectResult(CreateProblem(StatusCodes.Status403Forbidden, GenericForbiddenMessage))
        {
            StatusCode = StatusCodes.Status403Forbidden,
        };
    }

    /// <summary>Appends the scoped bootstrap password-change cookie — the only thing a caller who still
    /// owes a forced password rotation may leave a login route with. Every login-ending route must issue it identically.</summary>
    protected void AppendBootstrapPasswordChangeCookie(string changePasswordToken)
    {
        Response.Cookies.Append("reeve_bootstrap", changePasswordToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/api/auth",
            MaxAge = TimeSpan.FromMinutes(10)
        });
    }

    /// <summary>The permission 403, marked so the client can offer the script approval it lacks and name the nodes.</summary>
    protected ObjectResult ScriptApprovalRequired(Reeve.Application.Blueprints.BlueprintCSharpScriptApprovalRequiredException ex)
    {
        var result = ForbiddenFromPermission(ex);
        if (result.Value is ProblemDetails problem)
        {
            problem.Extensions["errorCode"] = Reeve.Application.Blueprints.BlueprintCSharpScriptApprovalRequiredException.ErrorCode;
            problem.Extensions["scriptNodeIds"] = ex.ScriptNodeIds;
        }
        return result;
    }

    protected static ProblemDetails CreateNotPoolHostProblem(int statusCode, Reeve.Application.Plugins.PluginInstanceNotPoolHostException exception)
        => CreateProblemWithCode(statusCode, Reeve.Application.Plugins.PluginInstanceNotPoolHostException.ErrorCode, exception.Message);

    /// <summary>Creates a ProblemDetails with a machine-parseable error code in Extensions.</summary>
    protected static ProblemDetails CreateProblemWithCode(int statusCode, string errorCode, string detail)
    {
        var problem = new ProblemDetails
        {
            Status = statusCode,
            Detail = ScrubParameterSuffix(detail)
        };
        problem.Extensions["errorCode"] = errorCode;
        return problem;
    }
}

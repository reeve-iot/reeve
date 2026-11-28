using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Controllers;

/// <summary>Anonymous because the sign-in screen needs it too. The compensating control is the content: only values
/// every visitor's browser receives anyway, and nothing at all for a feature that is switched off.</summary>
[ApiController]
[Route("api/client-config")]
[AllowWhenFenced]
[SkipReadIndex]
[AllowAnonymous]
public sealed class ClientConfigController(ErrorReportingOptions errorReporting, IAppVersionProvider appVersion)
    : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<ClientConfigResponse>(StatusCodes.Status200OK)]
    public ActionResult<ClientConfigResponse> Get()
    {
        var frontend = errorReporting.Frontend;
        var reporting = frontend.Enabled && !string.IsNullOrWhiteSpace(frontend.Dsn)
            ? new FrontendErrorReportingResponse(frontend.Dsn, NullIfBlank(frontend.Tunnel), errorReporting.Environment,
                appVersion.InformationalVersion)
            : null;
        return Ok(new ClientConfigResponse(reporting));
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

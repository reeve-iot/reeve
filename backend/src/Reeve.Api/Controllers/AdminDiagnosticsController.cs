using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Reeve.Api.Diagnostics;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Provides the in-process log buffer to authorized administrators. The logs endpoint is disabled
/// outside Development/E2E.</summary>
[ApiController]
[Route("api/admin/diagnostics")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.UsersManage)]
[NoResponseCompression]
public sealed class AdminDiagnosticsController : ReeveControllerBase
{
    /// <summary>Hard cap on the <c>maxLines</c> query parameter.</summary>
    public const int HardMaxLines = 5000;

    /// <summary>Default <c>maxLines</c> when the query parameter is omitted.</summary>
    public const int DefaultMaxLines = 1000;

    private readonly DiagnosticsLogBuffer buffer;
    private readonly IHostEnvironment environment;
    private readonly IDeploymentCapabilities deploymentCapabilities;

    public AdminDiagnosticsController(
        IHostEnvironment environment,
        DiagnosticsLogBuffer buffer,
        IDeploymentCapabilities deploymentCapabilities)
    {
        this.environment = environment;
        this.buffer = buffer;
        this.deploymentCapabilities = deploymentCapabilities;
    }

    /// <summary>Returns log entries newer than <paramref name="since"/> (or all, if omitted), paged by
    /// <paramref name="maxLines"/> (see <see cref="DefaultMaxLines"/>/<see cref="HardMaxLines"/>).</summary>
    [HttpGet("logs")]
    [ProducesResponseType<DiagnosticsLogResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public ActionResult<DiagnosticsLogResponse> GetLogs(
        [FromQuery] DateTimeOffset? since = null,
        [FromQuery] int? maxLines = null)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.DiagnosticLogs, CapabilityCaller.Actor, "Reading the host log is refused.");
        if (!IsDiagnosticsEnvironment())
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(
                StatusCodes.Status403Forbidden,
                "Diagnostics log endpoint is disabled outside Development / E2E environments."));
        }

        var effectiveMaxLines = maxLines is null or <= 0 ? DefaultMaxLines : Math.Min(maxLines.Value, HardMaxLines);

        var entries = buffer.Snapshot(since, effectiveMaxLines, out var truncated);
        var dtos = entries
            .Select(e => new DiagnosticsLogEntryDto(
                e.TimestampUtc,
                e.Level,
                e.Message,
                e.Exception,
                e.Properties))
            .ToList();

        return Ok(new DiagnosticsLogResponse(dtos, truncated));
    }

    private bool IsDiagnosticsEnvironment()
    {
        return environment.IsDevelopment() || environment.IsEnvironment("E2E");
    }
}

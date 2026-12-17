using System.Net.Mime;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

using PluginRequiredFieldsMissingException = Reeve.Application.Plugins.PluginRequiredFieldsMissingException;
using PluginConfigFieldInvalidException = Reeve.Application.Plugins.PluginConfigFieldInvalidException;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/plugins")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginsController(
    IPluginManagementService pluginManagementService,
    IAuditWriter auditWriter,
    PluginDiagnosticsService pluginDiagnosticsService,
    PluginViewService pluginViewService,
    IOptions<PluginDiagnosticsViewOptions> diagnosticsViewOptions) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";
    private const string PluginInstanceNotFoundMessage = "Plugin instance not found";
    private const string ReasonKey = "reason";

    private readonly IPluginManagementService pluginManagementService = pluginManagementService;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly PluginDiagnosticsService pluginDiagnosticsService = pluginDiagnosticsService;
    private readonly PluginViewService pluginViewService = pluginViewService;
    private readonly IOptions<PluginDiagnosticsViewOptions> diagnosticsViewOptions = diagnosticsViewOptions;

    internal const string PluginTypeNotLoadedRetryAfterSeconds = "5";

    private static readonly JsonSerializerOptions DiagnosticsSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    [HttpGet("types")]
    [ProducesResponseType<IReadOnlyCollection<PluginTypeResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<PluginTypeResponse>>> GetPluginTypes(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.GetPluginTypesAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("instances")]
    [ProducesResponseType<IReadOnlyCollection<PluginInstanceResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<PluginInstanceResponse>>> GetInstances(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.GetInstancesAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>Aggregated, plugin-contributed sidebar navigation entries for the user's enabled, live plugin
    /// instances. <c>integrations.manage</c> is enforced inside the service; missing entries never error.</summary>
    [HttpGet("navigation")]
    [ProducesResponseType<IReadOnlyCollection<PluginNavEntryResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<PluginNavEntryResponse>>> GetNavigation(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.GetNavigationEntriesAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("instances/{id:guid}")]
    [ProducesResponseType<PluginInstanceResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginInstanceResponse>> GetInstance(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.GetInstanceAsync(userId, id, cancellationToken));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("instances")]
    [ProducesResponseType<PluginInstanceResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<PluginInstanceResponse>> CreateInstance([FromBody] CreatePluginInstanceRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var result = await pluginManagementService.CreateInstanceAsync(userId, request, cancellationToken);
            await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.installed", "PluginInstance", result.Id, new { result.PluginTypeId, result.DisplayName }), cancellationToken);
            return CreatedAtAction(nameof(GetInstance), new { id = result.Id }, result);
        }
        catch (PluginTypeNotFoundException exception)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, exception.Message));
        }
        catch (PluginTypeNotLoadedException exception)
        {
            Response.Headers.RetryAfter = PluginTypeNotLoadedRetryAfterSeconds;
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, exception.Message));
        }
        catch (PluginRequiredFieldsMissingException exception)
        {
            return BadRequest(CreateRequiredFieldsProblem(exception));
        }
        catch (PluginConfigFieldInvalidException exception)
        {
            return BadRequest(CreateInvalidFieldsProblem(exception));
        }
        catch (PluginWorkloadConsentNotCoveredException exception)
        {
            var problem = CreateProblem(StatusCodes.Status409Conflict, exception.Message);
            problem.Extensions[ReasonKey] = PluginWorkloadConsentNotCoveredException.Reason;
            problem.Extensions["uncovered"] = exception.Uncovered;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("instances/{id:guid}")]
    [ProducesResponseType<PluginInstanceResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginInstanceResponse>> UpdateInstance(Guid id, [FromBody] UpdatePluginInstanceRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var result = await pluginManagementService.UpdateInstanceAsync(userId, id, request, cancellationToken);
            await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.config.updated", "PluginInstance", id, new { result.DisplayName }), cancellationToken);
            return Ok(result);
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (PluginRequiredFieldsMissingException exception)
        {
            return BadRequest(CreateRequiredFieldsProblem(exception));
        }
        catch (PluginConfigFieldInvalidException exception)
        {
            return BadRequest(CreateInvalidFieldsProblem(exception));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpDelete("instances/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteInstance(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await pluginManagementService.DeleteInstanceAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (PluginWorkloadTeardownNotConfirmedException exception)
        {
            return StatusCode(
                StatusCodes.Status409Conflict,
                CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (PluginInstallFailedException exception) when (exception.Reason == PluginInstallFailedException.InstallInProgressReason)
        {
            var problem = CreateProblem(StatusCodes.Status409Conflict, exception.Message);
            problem.Extensions[ReasonKey] = exception.Reason;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (PluginInstanceFeedsUtilityMetersException exception)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Utility meters read from this plugin's devices",
                Detail = exception.Message,
            };
            problem.Extensions[ReasonKey] = PluginInstanceFeedsUtilityMetersException.Reason;
            problem.Extensions["meters"] = exception.MeterNames;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>Removes an installed plugin type cluster-wide. Never installed, shipped in the image and
    /// platform-owned are all 404 here — none of the three is a record the operator can remove. The request waits up
    /// to 30 s for the live runs that use the type's native blocks; a caller that sends
    /// <c>Prefer: return=representation</c> gets what happened to them (200), any other caller 204.</summary>
    [HttpDelete("types/{pluginTypeId}")]
    [ProducesResponseType<PluginUninstallResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UninstallType(string pluginTypeId, [FromHeader(Name = "Prefer")] string? prefer, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var outcome = await pluginManagementService.UninstallTypeAsync(userId, pluginTypeId, cancellationToken);
            return WantsRepresentation(prefer) ? Ok(outcome) : NoContent();
        }
        catch (PluginTypeHasInstancesException exception)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Plugin type still has instances",
                Detail = exception.Message,
            };
            problem.Extensions[ReasonKey] = "instances_exist";
            problem.Extensions["instances"] = exception.InstanceNames;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (PluginTypeNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin type is not installed"));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    private const string PluginOperationUnconfirmedCode = "plugin_operation_unconfirmed";

    private const string PluginPoolUnreachableCode = "plugin_pool_unreachable";

    [HttpPut("instances/{id:guid}/enabled")]
    [ProducesResponseType<PluginInstanceResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<PluginInstanceResponse>> SetEnabled(Guid id, [FromBody] SetPluginInstanceEnabledRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.SetEnabledAsync(userId, id, request.IsEnabled, cancellationToken));
        }
        catch (PluginOperationUnconfirmedException exception)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, CreateProblemWithCode(StatusCodes.Status504GatewayTimeout, PluginOperationUnconfirmedCode, exception.Message));
        }
        catch (PluginPoolUnreachableException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblemWithCode(StatusCodes.Status503ServiceUnavailable, PluginPoolUnreachableCode, exception.Message));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("instances/{id:guid}/resync")]
    [ProducesResponseType<IntegrationResyncResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IntegrationResyncResponse>> TriggerResync(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.TriggerResyncAsync(userId, id, cancellationToken));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (PluginNotInputException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (PluginInstanceNotPoolHostException exception)
        {
            return BadRequest(CreateNotPoolHostProblem(StatusCodes.Status400BadRequest, exception));
        }
        catch (PluginInstanceForwardRefusedException exception)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, exception.ErrorCode, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("instances/{id:guid}/reload-preview")]
    [ProducesResponseType<PluginReloadPreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginReloadPreviewResponse>> GetReloadPreview(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await pluginManagementService.GetReloadPreviewAsync(userId, id, cancellationToken));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("instances/{id:guid}/reload")]
    [ProducesResponseType<PluginReloadResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<PluginReloadResponse>> ReloadInstance(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var result = await pluginManagementService.ReloadInstanceAsync(userId, id, cancellationToken);
            return Ok(result);
        }
        catch (PluginOperationUnconfirmedException exception)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, CreateProblemWithCode(StatusCodes.Status504GatewayTimeout, PluginOperationUnconfirmedCode, exception.Message));
        }
        catch (PluginPoolUnreachableException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblemWithCode(StatusCodes.Status503ServiceUnavailable, PluginPoolUnreachableCode, exception.Message));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (PluginInstanceNotPoolHostException exception)
        {
            return StatusCode(StatusCodes.Status409Conflict, CreateNotPoolHostProblem(StatusCodes.Status409Conflict, exception));
        }
        catch (PluginInstanceForwardRefusedException exception)
        {
            return StatusCode(StatusCodes.Status409Conflict, CreateProblemWithCode(StatusCodes.Status409Conflict, exception.ErrorCode, exception.Message));
        }
        catch (InvalidOperationException exception) when (!DatabaseContention.IsDatabaseFault(exception))
        {
            return StatusCode(StatusCodes.Status409Conflict, CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [NoResponseCompression]
    [HttpGet("instances/{id:guid}/diagnostics")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadDiagnostics(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var payload = await pluginDiagnosticsService.BuildAsync(userId, id, cancellationToken);

            var timestamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
            var slug = SanitizePluginTypeIdForFilename(payload.PluginTypeId);
            var filename = $"diagnostics-{slug}-{payload.InstanceId:D}-{timestamp}.json";

            var json = JsonSerializer.Serialize(payload, DiagnosticsSerializerOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            await auditWriter.WriteAsync(
                new AuditEntry(
                    userId,
                    "plugin.diagnostics.downloaded",
                    "PluginInstance",
                    id,
                    new { pluginInstanceId = id, pluginTypeId = payload.PluginTypeId }),
                cancellationToken);

            Response.Headers.ContentDisposition = $"attachment; filename=\"{filename}\"";
            return File(bytes, MediaTypeNames.Application.Json + "; charset=utf-8");
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    private static ProblemDetails CreateRequiredFieldsProblem(PluginRequiredFieldsMissingException exception)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Detail = exception.Message,
            Extensions =
            {
                ["missingFields"] = exception.MissingFields,
                ["errorCode"] = "plugin_required_fields_missing",
            }
        };
        return problem;
    }

    internal static ProblemDetails CreateInvalidFieldsProblem(PluginConfigFieldInvalidException exception)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Detail = exception.Message,
            Extensions =
            {
                ["invalidFields"] = exception.InvalidFields,
                ["errorCode"] = "plugin_config_field_invalid",
            }
        };
        return problem;
    }

    private static string SanitizePluginTypeIdForFilename(string pluginTypeId)
    {
        if (string.IsNullOrEmpty(pluginTypeId)) return "unknown";
        var sb = new StringBuilder(pluginTypeId.Length);
        foreach (var ch in pluginTypeId)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')
            {
                sb.Append(ch);
            }
        }
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    /// <summary>Same payload as the download endpoint, but as plain JSON (no Content-Disposition) so the
    /// frontend can consume it directly. Iframe-kind views are additionally gated by <see cref="GetIframeAllowlist"/>.</summary>
    [NoResponseCompression]
    [HttpGet("instances/{id:guid}/diagnostics-view")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDiagnosticsView(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }
        try
        {
            var payload = await pluginDiagnosticsService.BuildAsync(userId, id, cancellationToken);
            return new JsonResult(payload, DiagnosticsSerializerOptions);
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PluginInstanceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>Server-driven content for one plugin view. Requires <c>integrations.manage</c> (enforced in
    /// <see cref="PluginViewService"/>) and a 3-second build budget; a timeout or unknown/opted-out view yields 404.</summary>
    [NoResponseCompression]
    [HttpGet("instances/{id:guid}/views/{viewId}")]
    [ProducesResponseType<PluginViewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetView(Guid id, string viewId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }
        try
        {
            var payload = await pluginViewService.BuildAsync(userId, id, viewId, cancellationToken);
            if (payload is null)
            {
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin view not found"));
            }
            return new JsonResult(payload, DiagnosticsSerializerOptions);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>Configured per-instance iframe allowlist (<c>PluginDiagnostics:IframeAllowlist</c>) for
    /// rendering <c>Iframe</c>-kind views; the frontend caches this once per session.</summary>
    [HttpGet("diagnostics/iframe-allowlist")]
    [ProducesResponseType<PluginDiagnosticsIframeAllowlistResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public ActionResult<PluginDiagnosticsIframeAllowlistResponse> GetIframeAllowlist()
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }
        var ids = diagnosticsViewOptions.Value.IframeAllowlist
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray();
        return Ok(new PluginDiagnosticsIframeAllowlistResponse(ids));
    }

    private static bool WantsRepresentation(string? prefer) =>
        prefer is not null && prefer
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(preference => string.Equals(preference, "return=representation", StringComparison.OrdinalIgnoreCase));
}

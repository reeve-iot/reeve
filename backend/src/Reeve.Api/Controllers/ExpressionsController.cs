using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Automations;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Api.Controllers;

/// <summary>The autocomplete schema for the expression editor. Preview itself is mounted by the library —
/// see <c>MapReeveWorkflowExpressionApi</c>; what stays here needs Reeve's trigger registry.</summary>
[ApiController]
[Route("api/expressions")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class ExpressionsController(
    IWorkflowService workflowService,
    Reeve.Application.Helpers.IHelperExpressionSchemaProvider helperSchemaProvider,
    IAuthorizationService authorizationService) : ReeveControllerBase
{
    private const string NamespaceKey = "namespace";

    /// <summary>Scope naming a helper expression rather than a workflow one: its context has no trigger,
    /// parameters or previous run, so offering those namespaces would suggest paths that resolve to null.</summary>
    public const string HelperScope = "helper";

    private readonly IWorkflowService workflowService = workflowService;
    private readonly Reeve.Application.Helpers.IHelperExpressionSchemaProvider helperSchemaProvider = helperSchemaProvider;

    /// <summary>Autocomplete schema for the expression editor: the fixed namespace roster, plus — when
    /// <paramref name="scope"/> names a workflow — the trigger leaves that workflow's triggers declare.</summary>
    [HttpGet("context-schema")]
    [ProducesResponseType<ExpressionContextSchemaResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ExpressionContextSchemaResponse>> GetContextSchema(
        [FromQuery] string? scope, CancellationToken cancellationToken)
    {
        var helperScope = string.Equals(scope, HelperScope, StringComparison.Ordinal);
        var authoringPermission = helperScope ? PermissionCodes.HelpersManage : PermissionCodes.AutomationsManage;
        if (!(await authorizationService.AuthorizeAsync(User, resource: null, authoringPermission)).Succeeded)
        {
            return Forbid();
        }

        if (helperScope)
        {
            if (DeviceFilteredTokenAuthoring.Refuses(User))
                return DeviceFilteredTokenAuthoring.Refusal();

            if (!TryGetCurrentUserId(out var helperUserId))
                return Unauthorized();

            var helperRoots = await helperSchemaProvider.GetHelperSchemaAsync(helperUserId, cancellationToken);
            return Ok(new ExpressionContextSchemaResponse(helperRoots));
        }

        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        IReadOnlyList<ExpressionContextSchemaNode>? triggerLeaves = null;
        if (TryParseWorkflowScope(scope, out var workflowId))
        {
            var leaves = await workflowService.GetTriggerPayloadSchemaAsync(userId, workflowId, cancellationToken);
            triggerLeaves = leaves.Count == 0 ? null : leaves.ToArray();
        }

        var roots = new List<ExpressionContextSchemaNode>
        {
            new("trigger", NamespaceKey, triggerLeaves),
            ClockExpressionSchema.Now,
            new("parameter", NamespaceKey, null),
            new("previous", NamespaceKey, null),
            await helperSchemaProvider.GetWorkflowHelperSchemaAsync(userId, cancellationToken),
        };
        return Ok(new ExpressionContextSchemaResponse(roots));
    }

    private static bool TryParseWorkflowScope(string? scope, out Guid workflowId)
    {
        workflowId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(scope))
            return false;

        const string previewPrefix = "workflow-run-preview:";
        const string workflowPrefix = "workflow:";
        var suffix =
            scope.StartsWith(previewPrefix, StringComparison.Ordinal) ? scope[previewPrefix.Length..] :
            scope.StartsWith(workflowPrefix, StringComparison.Ordinal) ? scope[workflowPrefix.Length..] :
            null;

        return suffix is not null && Guid.TryParse(suffix, out workflowId);
    }
}

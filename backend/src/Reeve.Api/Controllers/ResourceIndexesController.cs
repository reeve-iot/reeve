using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Authorization;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/resource-indexes")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
public sealed class ResourceIndexesController(
    IResourceIndexService indexService,
    IHostApplicationLifetime hostLifetime) : ReeveControllerBase
{
    private static readonly TimeSpan ManualSyncTimeout = TimeSpan.FromMinutes(10);

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<ResourceIndexDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<ResourceIndexDto>>> GetIndexes(CancellationToken cancellationToken)
        => Ok((await indexService.GetIndexesAsync(cancellationToken)).Select(ShownToCaller).ToArray());

    private ResourceIndexDto ShownToCaller(ResourceIndexDto index) =>
        MayManageIntegrations ? index : index with { LastSyncError = WithheldText.Of(index.LastSyncError) };

    [HttpPost]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<ResourceIndexDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ResourceIndexDto>> AddIndex([FromBody] AddResourceIndexRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try
        {
            var index = await indexService.AddIndexAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetIndexes), new { id = index.Id }, index);
        }
        catch (InvalidResourceIndexUrlException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<ResourceIndexDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ResourceIndexDto>> UpdateIndex(Guid id, [FromBody] UpdateResourceIndexRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try
        {
            return Ok(await indexService.UpdateIndexAsync(userId, id, request, cancellationToken));
        }
        catch (InvalidResourceIndexUrlException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (ResourceIndexNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Index not found"));
        }
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteIndex(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try
        {
            await indexService.DeleteIndexAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (ResourceIndexNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Index not found"));
        }
    }

    [HttpPost("{id:guid}/sync")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SyncIndex(Guid id)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();

        using var sync = CancellationTokenSource.CreateLinkedTokenSource(hostLifetime.ApplicationStopping);
        sync.CancelAfter(ManualSyncTimeout);

        try
        {
            await indexService.SyncIndexAsync(userId, id, sync.Token);
            return Accepted();
        }
        catch (ResourceIndexNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Index not found"));
        }
        catch (Exception ex) when (ex is RepositorySyncFailedException or TimeoutException or OperationCanceledException)
        {
            return Accepted();
        }
    }
}

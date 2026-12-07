using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/widgets/repositories")]
[Authorize(Policy = PermissionCodes.WidgetsRepositoriesManage)]
public sealed class WidgetRepositoriesController(IWidgetRepositoryService repositoryService) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<WidgetRepositoryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<WidgetRepositoryDto>>> GetRepositories(CancellationToken cancellationToken)
    {
        var repos = await repositoryService.GetRepositoriesAsync(cancellationToken);
        return Ok(repos);
    }

    [HttpPost]
    [ProducesResponseType<WidgetRepositoryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<WidgetRepositoryDto>> AddRepository([FromBody] AddWidgetRepositoryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var repo = await repositoryService.AddRepositoryAsync(userId, request, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(GetRepositories), new { id = repo.Id }, repo);
        }
        catch (InvalidWidgetRepositoryUrlException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteRepository(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await repositoryService.DeleteRepositoryAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
    }

    [HttpPatch("{id:guid}")]
    [ProducesResponseType<WidgetRepositoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WidgetRepositoryDto>> UpdateRepository(Guid id, [FromBody] UpdateWidgetRepositoryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var repo = await repositoryService.UpdateRepositoryAsync(userId, id, request, cancellationToken: cancellationToken);
            return Ok(repo);
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
    }

    [HttpPost("{id:guid}/sync")]
    [EnableRateLimiting("widgets-sync")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SyncRepository(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await repositoryService.SyncRepositoryAsync(userId, id, cancellationToken: cancellationToken);
            return Accepted();
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (InvalidWidgetManifestException ex)
        {
            _ = ex;
            return Accepted();
        }
        catch (HttpRequestException ex)
        {
            _ = ex;
            return Accepted();
        }
        catch (TaskCanceledException ex)
        {
            _ = ex;
            return Accepted();
        }
    }
}

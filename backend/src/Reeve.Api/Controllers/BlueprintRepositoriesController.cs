using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/blueprints/repositories")]
[Authorize(Policy = PermissionCodes.BlueprintsRepositoriesManage)]
public sealed class BlueprintRepositoriesController(IBlueprintRepositoryService repositoryService) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<BlueprintRepositoryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<BlueprintRepositoryDto>>> GetRepositories(CancellationToken cancellationToken)
    {
        var repos = await repositoryService.GetRepositoriesAsync(cancellationToken);
        return Ok(repos);
    }

    [HttpPost]
    [ProducesResponseType<BlueprintRepositoryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BlueprintRepositoryDto>> AddRepository([FromBody] AddBlueprintRepositoryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var repo = await repositoryService.AddRepositoryAsync(userId, request, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(GetRepositories), new { id = repo.Id }, repo);
        }
        catch (InvalidBlueprintRepositoryUrlException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRepository(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await repositoryService.DeleteRepositoryAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (BlueprintRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
    }

    [HttpPatch("{id:guid}")]
    [ProducesResponseType<BlueprintRepositoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BlueprintRepositoryDto>> UpdateRepository(Guid id, [FromBody] UpdateBlueprintRepositoryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var repo = await repositoryService.UpdateRepositoryAsync(userId, id, request, cancellationToken: cancellationToken);
            return Ok(repo);
        }
        catch (BlueprintRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
    }

    [HttpPost("{id:guid}/sync")]
    [EnableRateLimiting("blueprints-sync")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SyncRepository(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await repositoryService.SyncRepositoryAsync(userId, id, cancellationToken: cancellationToken);
            return Accepted();
        }
        catch (BlueprintRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (BlueprintRepositorySyncInProgressException ex)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, ex.Message));
        }
        catch (InvalidBlueprintManifestException ex)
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

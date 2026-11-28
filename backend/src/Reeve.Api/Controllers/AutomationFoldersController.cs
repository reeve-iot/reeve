using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/automation-folders")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class AutomationFoldersController(IAutomationFolderService folderService) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<AutomationFolderResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<AutomationFolderResponse>>> GetFolders(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var folders = await folderService.GetFoldersAsync(userId, cancellationToken);
        return Ok(folders);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<AutomationFolderResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationFolderResponse>> GetFolder(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var folder = await folderService.GetFolderAsync(userId, id, cancellationToken);
            return Ok(folder);
        }
        catch (AutomationFolderNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Folder not found"));
        }
    }

    [HttpPost]
    [ProducesResponseType<AutomationFolderResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AutomationFolderResponse>> CreateFolder([FromBody] CreateAutomationFolderRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var folder = await folderService.CreateFolderAsync(userId, request, cancellationToken);
        return CreatedAtAction(nameof(GetFolder), new { id = folder.Id }, folder);
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<AutomationFolderResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationFolderResponse>> UpdateFolder(Guid id, [FromBody] UpdateAutomationFolderRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var folder = await folderService.UpdateFolderAsync(userId, id, request, cancellationToken);
            return Ok(folder);
        }
        catch (AutomationFolderNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Folder not found"));
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteFolder(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await folderService.DeleteFolderAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (AutomationFolderNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Folder not found"));
        }
    }
}

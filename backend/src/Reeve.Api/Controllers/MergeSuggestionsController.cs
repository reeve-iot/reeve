using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/merge-suggestions")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class MergeSuggestionsController(ILogicalDeviceService logicalDeviceService) : ReeveControllerBase
{
    private readonly ILogicalDeviceService logicalDeviceService = logicalDeviceService;

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<MergeSuggestionDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MergeSuggestionDto>>> GetMergeSuggestions(CancellationToken cancellationToken)
    {
        return Ok(await logicalDeviceService.GetMergeSuggestionsAsync(cancellationToken));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DismissMergeSuggestion(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.DismissMergeSuggestionAsync(id, cancellationToken);
            return NoContent();
        }
        catch (MergeSuggestionNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Merge suggestion not found"));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }
}

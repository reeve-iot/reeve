using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Dependents;
using Reeve.Api.Http;
using Reeve.Application;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/scenes")]
public sealed class ScenesController(ISceneService sceneService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";
    private const string SceneNotFoundMessage = "Scene not found";

    private readonly ISceneService sceneService = sceneService;

    [HttpGet]
    [Authorize(Policy = "ScenesView")]
    [ProducesResponseType<IReadOnlyCollection<SceneSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<SceneSummaryResponse>>> GetScenes(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var scenes = await sceneService.GetScenesAsync(userId, cancellationToken);
        return Ok(scenes);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = "ScenesView")]
    [ProducesResponseType<SceneResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SceneResponse>> GetScene(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var scene = await sceneService.GetSceneAsync(userId, id, cancellationToken);
            return Ok(scene);
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
    }

    [HttpPost]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType<SceneResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SceneResponse>> CreateScene([FromBody] CreateSceneRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var scene = await sceneService.CreateSceneAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetScene), new { id = scene.Id }, scene);
        }
        catch (DuplicateResourceException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType<SceneResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SceneResponse>> UpdateScene(Guid id, [FromBody] UpdateSceneRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var scene = await sceneService.UpdateSceneAsync(userId, id, request, cancellationToken);
            return Ok(scene);
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteScene(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await sceneService.DeleteSceneAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
    }

    [HttpGet("{id:guid}/dependents")]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType<IReadOnlyList<DependentResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<DependentResponse>>> GetSceneDependents(Guid id,
        [FromServices] IDependentsReader dependents, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await dependents.OfSceneAsync(userId, id, cancellationToken));
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
    }

    [HttpPost("{id:guid}/activate")]
    [Authorize(Policy = "ScenesView")]
    [ProducesResponseType<SceneActivationResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<SceneActivationResult>> ActivateScene(Guid id)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return await AcceptedAction.RunAsync(HttpContext, async limit =>
                Ok(await sceneService.ActivateSceneAsync(userId, id, limit)));
        }
        catch (SceneAccessDeniedException exception)
        {
            return ForbiddenFromPermission(exception);
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
    }

    [HttpPut("{id:guid}/enabled")]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetSceneEnabled(Guid id, [FromBody] SetSceneEnabledRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await sceneService.SetSceneEnabledAsync(userId, id, request.IsEnabled, cancellationToken);
            return NoContent();
        }
        catch (SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, SceneNotFoundMessage));
        }
    }

    [HttpPost("from-current-state")]
    [Authorize(Policy = PermissionCodes.ScenesManage)]
    [ProducesResponseType<SceneDefinitionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SceneDefinitionResponse>> GenerateSceneDefinitionFromCurrentState([FromBody] SceneDefinitionRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var result = await sceneService.GenerateSceneDefinitionFromCurrentStateAsync(userId, request, cancellationToken);
            return Ok(result);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }
}

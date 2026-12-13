using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using AppCredentialDto = Reeve.Application.Repositories.RepositoryCredentialDto;
using CredentialDto = Reeve.Contracts.RepositoryCredentialDto;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/repository-credentials")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
[NoResponseCompression]
public sealed class RepositoryCredentialsController(IRepositoryCredentialStore store) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CredentialDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<CredentialDto>>> List(CancellationToken cancellationToken)
    {
        var rows = await store.ListAsync(cancellationToken);
        return Ok(rows.Select(ToContract).ToArray());
    }

    [HttpPost]
    [ProducesResponseType<CredentialDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CredentialDto>> Create([FromBody] CreateRepositoryCredentialRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();

        if (string.IsNullOrWhiteSpace(request.Host))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Host is required."));
        if (!CredentialScope.TryParse(request.Host, out _))
        {
            var refusal = new InvalidCredentialScopeException(request.Host);
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, refusal.Reason, refusal.Message));
        }
        if (string.IsNullOrWhiteSpace(request.Label))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Label is required."));
        if (string.IsNullOrWhiteSpace(request.Token))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Token is required."));

        var created = await store.CreateAsync(userId, request.Host, request.Label.Trim(), request.Token, cancellationToken: cancellationToken);
        var dto = ToContract(created);
        return CreatedAtAction(nameof(List), new { id = dto.Id }, dto);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try
        {
            await store.DeleteAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (RepositoryCredentialNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Credential not found"));
        }
    }

    private static CredentialDto ToContract(AppCredentialDto c)
        => new(c.Id, c.Host, c.Label, c.CreatedByUserId, c.CreatedAtUtc);
}

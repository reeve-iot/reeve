using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/secrets/references")]
[Authorize(Policy = PermissionCodes.SecretsBind)]
public sealed class SecretReferencesController(ISecretReferenceRefreshService refreshService) : ReeveControllerBase
{
    [HttpPost("refresh")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        var applied = await refreshService.RefreshAcrossClusterAsync(CancellationToken.None).ConfigureAwait(false);
        return applied
            ? Accepted()
            : StatusCode(StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, "The refresh lost its ownership of the kind before it finished; retry."));
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Api.Controllers;

/// <summary>Admin API for the object-storage backend selector and migration engine.</summary>
[ApiController]
[Route("api/admin/storage")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.HomeManage)]
public sealed class AdminStorageController : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IObjectStorageAdministrationService _service;

    public AdminStorageController(IObjectStorageAdministrationService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    [HttpGet]
    public async Task<ActionResult<ObjectStorageBackendStateDto>> Get(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await _service.GetBackendStateAsync(ct));
    }

    [HttpGet("migration")]
    public async Task<ActionResult<ObjectStorageMigrationStateDto>> GetMigration(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await _service.GetMigrationStateAsync(ct));
    }

    [HttpPost("migration/abort")]
    public async Task<ActionResult<ObjectStorageMigrationStateDto>> AbortMigration(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await _service.AbortMigrationAsync(userId, ct: ct));
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    [HttpPost("providers")]
    public async Task<ActionResult<ObjectStorageProviderDto>> AddProvider([FromBody] ObjectStorageProviderRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await _service.AddProviderAsync(request, ct));
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    [HttpPut("providers/{name}")]
    public async Task<ActionResult<ObjectStorageProviderDto>> UpdateProvider(
        string name, [FromBody] ObjectStorageProviderRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await _service.UpdateProviderAsync(name, request, ct));
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    [HttpDelete("providers/{name}")]
    public async Task<IActionResult> RemoveProvider(string name, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await _service.RemoveProviderAsync(name, ct);
            return NoContent();
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    [HttpPost("switch")]
    public async Task<ActionResult<SwitchBackendResult>> Switch([FromBody] SwitchBackendRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await _service.StartSwitchAsync(request, ct: ct));
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
        catch (BackendSwitchRefusedException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPost("purge-old-backend")]
    public async Task<ActionResult<PurgeResult>> PurgeOldBackend(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var count = await _service.PurgeOldBackendAsync(ct: ct);
            return Ok(new PurgeResult(count));
        }
        catch (StorageProviderRefusedException ex)
        {
            return Refused(ex);
        }
        catch (BackendSwitchRefusedException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    private ObjectResult Refused(StorageProviderRefusedException ex) =>
        StatusCode(StatusCodes.Status409Conflict, CreateProblemWithCode(StatusCodes.Status409Conflict, ex.Code, ex.Message));
}

using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Authorization;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Manages the current user's personal access tokens (PATs). Requires interactive
/// (session-cookie) auth so a PAT cannot mint or revoke other PATs.</summary>
[ApiController]
[Route("api/users/me/tokens")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class PersonalAccessTokensController(
    IPersonalAccessTokenService tokenService,
    IPatScopeValidator scopeValidator,
    AppAuthorizationService authorizationService) : ReeveControllerBase
{
    private const string UnauthenticatedValue = "Unauthenticated";

    private readonly IPersonalAccessTokenService tokenService = tokenService;
    private readonly IPatScopeValidator scopeValidator = scopeValidator;
    private readonly AppAuthorizationService authorizationService = authorizationService;

    /// <summary>Lists the active and revoked tokens for the current user. The raw token is never returned.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PersonalAccessTokenResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PersonalAccessTokenResponse>>> List(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var tokens = await tokenService.ListForUserAsync(userId, cancellationToken);
        return Ok(tokens);
    }

    /// <summary>The permission codes the caller may put in a token's scope: their own permissions
    /// clamped to <see cref="PatCapabilityCeiling"/>, so the picker only offers what won't 403.</summary>
    [HttpGet("permissions")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<string>>> AssignablePermissions(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var userPermissions = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);

        var assignable = PatCapabilityCeiling.Clamp(userPermissions)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Ok(assignable);
    }

    /// <summary>Creates a new personal access token. The raw token value is returned exactly once.</summary>
    [HttpPost]
    [EnableRateLimiting("pat-create")]
    [ProducesResponseType<CreatePersonalAccessTokenResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<CreatePersonalAccessTokenResponse>> Create(
        [FromBody] CreatePersonalAccessTokenRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Token name is required."));
        }

        if (request.Name.Length > 200)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Token name must be at most 200 characters."));
        }

        if (request.Notes is { Length: > 500 })
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Notes must be at most 500 characters."));
        }

        string? scopesJson = null;
        var warnings = new List<string>();
        if (request.Scopes is not null)
        {
            var scope = PayloadToScope(request.Scopes, out var schemaError);
            if (schemaError is not null)
            {
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, schemaError));
            }

            var userPermissions = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
            var validation = await scopeValidator.ValidateAsync(scope!, userPermissions, cancellationToken);
            if (!validation.IsValid)
            {
                return BadRequest(CreateValidationProblem(validation.Errors));
            }

            warnings.AddRange(validation.Warnings);
            scopesJson = PatScopeJson.Serialize(scope!);
        }

        string? ipAllowlistJson = null;
        if (request.IpAllowlist is { Count: > 0 })
        {
            try
            {
                _ = CidrMatcher.ParseAll(request.IpAllowlist);
            }
            catch (FormatException ex)
            {
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Invalid CIDR in ipAllowlist: {ex.Message}"));
            }

            ipAllowlistJson = JsonSerializer.Serialize(request.IpAllowlist);
        }

        try
        {
            var issued = await tokenService.IssueAsync(
                new PatIssueRequest(
                    UserId: userId,
                    Name: request.Name,
                    ExpiresAtUtc: request.ExpiresAtUtc,
                    ScopesJson: scopesJson,
                    IpAllowlistJson: ipAllowlistJson,
                    Notes: request.Notes),
                cancellationToken: cancellationToken);

            var response = new CreatePersonalAccessTokenResponse(
                issued.Token.Id,
                issued.Token.Name,
                issued.Token.Prefix,
                issued.Token.CreatedAtUtc,
                issued.Token.ExpiresAtUtc,
                issued.RawToken,
                issued.Token.Scopes,
                issued.Token.IpAllowlist,
                issued.Token.Notes,
                warnings.Count > 0 ? warnings : null);

            return CreatedAtAction(nameof(List), null, response);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    /// <summary>Revokes the specified token. Subsequent API requests using that token will fail with 401.</summary>
    [HttpDelete("{tokenId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Revoke(Guid tokenId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var revoked = await tokenService.RevokeAsync(userId, tokenId, new PatAudit(userId, "auth.pat.revoked"), cancellationToken);
        if (!revoked)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Token not found."));
        }

        return NoContent();
    }

    private static PatScope? PayloadToScope(PatScopePayload payload, out string? error)
    {
        error = null;
        if (payload.Permissions is null)
        {
            error = "scopes.permissions is required.";
            return null;
        }

        if (payload.Devices is null)
        {
            error = "scopes.devices is required.";
            return null;
        }

        var perms = payload.Permissions.Count == 1 && payload.Permissions[0] == "*"
            ? PatPermissionFilter.Wildcard
            : PatPermissionFilter.Explicit(payload.Permissions);

        PatDeviceFilter devices;
        var mode = (payload.Devices.Mode ?? string.Empty).ToLowerInvariant();
        switch (mode)
        {
            case "all":
                devices = new PatDeviceFilter { Mode = PatDeviceFilterMode.All };
                break;
            case "groups":
                devices = new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = payload.Devices.GroupIds ?? new List<Guid>() };
                break;
            case "devices":
                devices = new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = payload.Devices.DeviceIds ?? new List<Guid>() };
                break;
            default:
                error = $"Unknown device filter mode '{payload.Devices.Mode}'. Expected one of: all, groups, devices.";
                return null;
        }

        return new PatScope(perms, devices);
    }

    private static ValidationProblemDetails CreateValidationProblem(IReadOnlyList<PatScopeValidationError> errors)
    {
        var modelState = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var group in errors.GroupBy(e => e.Property, StringComparer.Ordinal))
        {
            modelState[group.Key] = group.Select(e => e.Message).ToArray();
        }

        return new ValidationProblemDetails(modelState)
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "Invalid scope.",
        };
    }
}

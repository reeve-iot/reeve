using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Reeve.Contracts;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Secrets;
using Reeve.Domain.Permissions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/secrets/providers")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class SecretProvidersController(
    ISecretProviderRegistry providers,
    Reeve.Application.Authorization.IAuthorizationService authorization,
    IAuditWriter audit,
    IOptionsMonitor<SecretReferenceOptions> options,
    SecretDiagnosticsSnapshot diagnostics,
    SecretProviderHealthSnapshot healthSnapshot,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private const string SecretProviderRequestFailedMessage = "Secret provider request failed.";

    [HttpGet("~/api/secrets/policy")]
    [ProducesResponseType<SecretProviderPolicyDto>(StatusCodes.Status200OK)]
    public IActionResult Policy(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryGetCurrentUserId(out _)) return Unauthorized();
        return Ok(new SecretProviderPolicyDto(options.CurrentValue.RequireReferences));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); }
        catch (PermissionDeniedException) { return Forbid(); }
        return Ok(new SecretProvidersResponseDto(providers.Providers.Select(provider => new SecretProviderDto(
            provider.Id, provider.Type, provider.AllowedPrefixes, provider.SupportsListing, provider.SupportsVersions)).ToArray(), options.CurrentValue.RequireReferences));
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); }
        catch (PermissionDeniedException) { return Forbid(); }
        var projections = providers.Providers.Select(provider =>
        {
            var detail = provider.OperationalDetails;
            var health = healthSnapshot.Get(provider.Id);
            return new SecretProviderDto(provider.Id, provider.Type, provider.AllowedPrefixes,
                provider.SupportsListing, provider.SupportsVersions)
            {
                Address = detail.Address,
                KvMount = detail.KvMount,
                AuthMethod = detail.AuthMethod,
                AuthRole = detail.AuthRole,
                AuthMountPath = detail.AuthMountPath,
                CaSource = detail.CaSource,
                LastCheckedAt = health?.CheckedAt,
                HealthStatus = health?.Status ?? "unknown",
                HealthReason = health?.Reason,
                NextRenewalAt = provider.NextRenewalAt
            };
        }).ToArray();
        return Ok(new SecretProvidersResponseDto(projections, options.CurrentValue.RequireReferences)
        {
            UnresolvedReferenceCount = diagnostics.UnresolvedReferenceCount,
            UnresolvedReferencesAsOf = diagnostics.UnresolvedReferencesAsOf
        });
    }

    [HttpGet("{id}/browse")]
    public async Task<IActionResult> Browse(string id, [FromQuery] string path, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); }
        catch (PermissionDeniedException) { return Forbid(); }
        deploymentCapabilities.Ensure(CapabilitySwitches.SecretReveal, CapabilityCaller.Actor, "Browsing a secret provider is refused.");
        if (!providers.TryGet(id, out var provider)) return NotFound();
        if (!provider.SupportsListing) return BadRequest();
        try { _ = SecretResolver.ValidateProviderReference(providers, new SecretReference(id, path, "browse")); }
        catch (SecretProviderException ex) { return Problem(statusCode: ex.Kind == SecretProviderFailureKind.Forbidden ? 403 : 400, title: SecretProviderRequestFailedMessage); }
        try { return Ok(await provider.ListAsync(path ?? string.Empty, ct)); }
        catch (SecretProviderException ex) { return Problem(statusCode: ex.Kind == SecretProviderFailureKind.Forbidden ? 403 : 400, title: SecretProviderRequestFailedMessage); }
    }

    [HttpGet("{id}/versions")]
    public async Task<IActionResult> Versions(string id, [FromQuery] string path, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); }
        catch (PermissionDeniedException) { return Forbid(); }
        deploymentCapabilities.Ensure(CapabilitySwitches.SecretReveal, CapabilityCaller.Actor, "Listing the versions of a provider secret is refused.");
        if (!providers.TryGet(id, out var provider)) return NotFound();
        if (!provider.SupportsVersions) return BadRequest();
        try { _ = SecretResolver.ValidateProviderReference(providers, new SecretReference(id, path, "versions")); }
        catch (SecretProviderException ex) { return Problem(statusCode: ex.Kind == SecretProviderFailureKind.Forbidden ? 403 : 400, title: SecretProviderRequestFailedMessage); }
        try { return Ok(await provider.GetVersionsAsync(path, ct)); }
        catch (SecretProviderException ex) { return Problem(statusCode: ex.Kind == SecretProviderFailureKind.Forbidden ? 403 : 400, title: SecretProviderRequestFailedMessage); }
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> Test(string id, [FromBody] SecretProviderTestRequestDto request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); }
        catch (PermissionDeniedException) { return Forbid(); }
        var kind = "Unknown";
        var length = (int?)null;
        var resolved = false;
        try
        {
            var parsed = new SecretReference(id, request.Path, request.Key, request.Version);
            var provider = SecretResolver.ValidateProviderReference(providers, parsed);
            var value = await provider.ReadAsync(parsed.Path, parsed.Key, parsed.Version, ct);
            resolved = true;
            length = value.Value.Length;
            kind = "None";
        }
        catch (SecretProviderException ex) { kind = ex.Kind.ToString(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            kind = "Cancelled";
        }
        catch (Exception) { kind = SecretProviderFailureKind.Unavailable.ToString(); }
        finally
        {
            await audit.WriteAsync(new AuditEntry(userId, "secrets.test", "SecretProvider", null,
                new { providerId = id, path = request.Path, key = request.Key, version = request.Version, resolved, length, errorKind = kind }), CancellationToken.None);
        }
        ct.ThrowIfCancellationRequested();
        return Ok(new SecretProviderTestResponseDto(resolved, length, kind));
    }
}

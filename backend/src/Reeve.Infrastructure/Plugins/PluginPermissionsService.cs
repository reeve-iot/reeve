using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginPermissionsService(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ISystemClock clock,
    PluginRegistry pluginRegistry,
    IClusterBus clusterBus,
    Microsoft.Extensions.Logging.ILogger<PluginPermissionsService> logger,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer,
    IConfigView<PluginTypeState> pluginTypeStateView,
    IDeploymentCapabilities deploymentCapabilities) : IPluginPermissionsService
{
    public async Task<PluginPermissionsResponse> GetPermissionsAsync(
        Guid actorUserId, string pluginTypeId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        var (repositoryId, requested) = await ResolveIdentityAsync(pluginTypeId, cancellationToken);
        var grant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking()
                .Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, pluginTypeId);

        if (grant is null && repositoryId == PluginGrant.BundledRepositoryId)
        {
            grant = new PluginGrant(
                repositoryId, pluginTypeId,
                requested.Codes.Distinct(StringComparer.Ordinal).ToList(),
                PluginDeviceTypeScope.FromNames(requested.DeviceTypeNames).ToNames().ToList(),
                requested.Hosts.ToList(),
                clock.UtcNow);
        }

        return Project(repositoryId, pluginTypeId, requested, grant);
    }

    public async Task<PluginPermissionsResponse> UpdatePermissionsAsync(
        Guid actorUserId, string pluginTypeId,
        UpdatePluginPermissionsRequest request, CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Changing the permissions granted to a plugin type is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        if (request is null) throw new ArgumentNullException(nameof(request));

        var (repositoryId, requested) = await ResolveIdentityAsync(pluginTypeId, cancellationToken);

        var grant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, pluginTypeId);

        var validated = PluginGrantValidation.Validate(
            requested,
            request.GrantedCodes,
            request.GrantedDeviceTypes,
            request.GrantedHosts,
            currentlyGrantedCodes: grant?.GrantedCodes().ToList());

        var grantedCodes = validated.Codes.ToList();
        var grantedTypes = validated.DeviceTypes.ToList();
        var grantedHosts = validated.Hosts.ToList();

        if (grant is null)
        {
            grant = new PluginGrant(repositoryId, pluginTypeId, grantedCodes, grantedTypes, grantedHosts, clock.UtcNow);
            db.PluginGrants.Add(grant);
        }
        else
        {
            grant.SetGrants(grantedCodes, grantedTypes, grantedHosts, clock.UtcNow);
        }
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(actorUserId, "plugin.permissions.changed",
            "PluginGrant", grant.Id, new { repositoryId, pluginTypeId, grantedCodes, grantedDeviceTypes = grantedTypes, grantedHosts }),
            cancellationToken);

        if (consentEnforcer is not null)
        {
            try
            {
                await consentEnforcer.EnforceModuleAsync(pluginTypeId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Enforcing workload consent after a permission change of '{PluginTypeId}' failed.", LogValue.Safe(pluginTypeId));
            }
        }

        await clusterBus.PublishAsync(
            ClusterChannels.WorkloadReconcileRequest,
            new WorkloadReconcileRequestMessage(InstanceId: null, Reason: "ConsentChanged"),
            cancellationToken);

        return Project(repositoryId, pluginTypeId, requested, grant);
    }

    private async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> ResolveIdentityAsync(
        string pluginTypeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId)) throw new PluginTypeNotFoundException(string.Empty);

        var pinned = pluginTypeStateView.TryGet();
        var entry = pinned?.Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        if (PluginTypeState.Uninstalled(entry))
            throw new PluginTypeNotFoundException(pluginTypeId.Trim());
        var builtInFactory = PluginTypeState.Offers(entry, pluginRegistry.FindRegistered(pluginTypeId))
            ? pluginRegistry.Find(pluginTypeId)
            : null;
        var builtInFallback = builtInFactory is not null
            ? PluginRequestedPermissionsResolver.FromFactory(builtInFactory)
            : PluginManifestPermissions.Empty;

        var (repositoryId, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
            db, pluginTypeId, builtInFallback, cancellationToken);

        var key = pluginTypeId.Trim().ToLowerInvariant();
        if (repositoryId == PluginGrant.BundledRepositoryId
            && builtInFactory is null
            && !await db.PluginInstallations
                .AnyAsync(i => i.PluginTypeId.Trim().ToLower() == key, cancellationToken)
            && !await db.PluginInstances
                .AnyAsync(i => i.PluginTypeId.Trim().ToLower() == key, cancellationToken))
        {
            throw new PluginTypeNotFoundException(pluginTypeId.Trim());
        }

        return (repositoryId, requested);
    }

    private static PluginPermissionsResponse Project(
        Guid repositoryId, string pluginTypeId, PluginManifestPermissions requested, PluginGrant? grant)
    {
        var requiredCodes = new HashSet<string>(requested.RequiredCodes, StringComparer.Ordinal);
        var grantedCodes = new HashSet<string>(grant?.GrantedCodes() ?? Array.Empty<string>(), StringComparer.Ordinal);

        var entries = requested.Codes
            .Distinct(StringComparer.Ordinal)
            .Select(c => new PluginPermissionEntry(c, true, requiredCodes.Contains(c), grantedCodes.Contains(c)))
            .ToList();

        var missingRequired = requested.RequiredCodes
            .Distinct(StringComparer.Ordinal)
            .Where(c => !grantedCodes.Contains(c))
            .ToList();

        var requestedTypes = PluginDeviceTypeScope.FromNames(requested.DeviceTypeNames).ToNames();
        var effectiveScope = PluginDeviceTypeScope.Clamp(grant?.GrantedDeviceTypes(), requested.DeviceTypeNames);
        var grantedTypes = effectiveScope.ToNames();
        var allTypes = effectiveScope.IsAllTypes;

        var hostScope = PluginHostScope.Clamp(grant?.GrantedHosts(), requested.Hosts);

        return new PluginPermissionsResponse(
            repositoryId, pluginTypeId, entries,
            requestedTypes.ToList(), grantedTypes.ToList(), allTypes, missingRequired,
            requested.Hosts.ToList(), hostScope.Tokens.ToList(), hostScope.AllowAnyHost);
    }
}

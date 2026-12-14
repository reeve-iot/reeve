using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations;

public sealed class IntegrationService(
    ReeveDbContext dbContext,
    IntegrationSettingsStore settingsStore,
    IFeatureConfig<OidcConfig> oidcConfig,
    IAuthorizationService authorizationService,
    ISystemClock systemClock,
    IPluginInstanceManager pluginInstanceManager,
    Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals poolHostRefusals) : IIntegrationService
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IntegrationSettingsStore settingsStore = settingsStore;
    private readonly IFeatureConfig<OidcConfig> oidcConfig = oidcConfig;
    private readonly IAuthorizationService authorizationService = authorizationService;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IPluginInstanceManager pluginInstanceManager = pluginInstanceManager;

    public async Task<IntegrationsResponse> GetIntegrationsAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        return new IntegrationsResponse(
            await GetStatusResponsesAsync(cancellationToken),
            await GetOidcResponseAsync(cancellationToken));
    }

    private async Task<OidcSettingsResponse> GetOidcResponseAsync(CancellationToken cancellationToken)
    {
        var response = oidcConfig.IsManaged
            ? ManagedResponse(oidcConfig.TryGet() ?? OidcConfig.Unset)
            : await settingsStore.GetOidcResponseAsync(cancellationToken);
        var issuers = response.Providers.Select(p => p.Issuer).ToHashSet();
        return response with { AdministratorHasLinkedIdentity = await HasAdministratorLinkAsync(issuers, cancellationToken) };
    }

    private static OidcSettingsResponse ManagedResponse(OidcConfig config) =>
        new(config.Enabled, config.DisableLocalLogin, config.Providers.Select(provider => new OidcProviderConfigurationResponse(
            provider.Id, provider.Name, provider.Issuer, provider.MetadataAddress, provider.AuthorizationEndpoint,
            provider.TokenEndpoint, provider.ClientId, provider.Scope, provider.CallbackPath, provider.AutoProvisionUsers,
            !string.IsNullOrWhiteSpace(provider.ClientSecret), provider.UseIdpRoles, provider.RolesClaimName)
        {
            TrustEmailForLinking = provider.TrustEmailForLinking,
            SkipTwoFactor = provider.SkipTwoFactor,
            ClientSecretManagedByDeployment = true,
        }).ToArray());

    private Task<bool> HasAdministratorLinkAsync(IReadOnlySet<string> issuers, CancellationToken cancellationToken)
        => OidcAdministratorLink.ExistsAsync(dbContext, issuers, cancellationToken);

    public async Task<OidcSettingsResponse> UpdateOidcAsync(Guid actorUserId, UpdateOidcSettingsRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        oidcConfig.EnsureWritable();

        var currentSettings = await settingsStore.GetOidcAsync(cancellationToken);
        await EnsureOidcRequestIsAllowedAsync(request, currentSettings, cancellationToken);

        ValidateOidcProviders(request.Providers, currentSettings);

        var previousSkipById = currentSettings.Providers.ToDictionary(
            entity => entity.Id,
            entity => entity.SkipTwoFactor);
        var newlySkipping = request.Providers
            .Where(provider => provider.SkipTwoFactor)
            .Where(provider => provider.Id is null
                || !previousSkipById.TryGetValue(provider.Id.Value, out var wasSkipping)
                || !wasSkipping)
            .ToArray();

        await settingsStore.SaveOidcAsync(request, systemClock.UtcNow, cancellationToken);

        foreach (var provider in newlySkipping)
        {
            dbContext.AuditEntries.Add(CreateAudit(
                actorUserId,
                "integrations.oidc.skip_two_factor_enabled",
                "integrations",
                "Reeve's second-factor challenge was disabled for an OIDC provider.",
                new
                {
                    provider.Name,
                    provider.Issuer,
                    provider.TrustEmailForLinking
                }));
        }

        var oidcStatus = OidcIntegrationStatus.For(request.Enabled && request.Providers.Count > 0);
        await UpdateStatusAsync(
            IntegrationKind.Oidc,
            oidcStatus,
            OidcIntegrationStatus.MessageOf(oidcStatus),
            "OIDC configuration saved.",
            actorUserId,
            "integrations.oidc.updated",
            new { request.Enabled, ProviderCount = request.Providers.Count },
            cancellationToken);

        return await GetOidcResponseAsync(cancellationToken);
    }

    private async Task EnsureOidcRequestIsAllowedAsync(UpdateOidcSettingsRequest request, IntegrationSettingsStore.StoredOidcSettings currentSettings, CancellationToken cancellationToken)
    {
        if (request.DisableLocalLogin)
        {
            if (!request.Enabled)
            {
                throw new IntegrationConfigurationException("Standard login can only be disabled when OIDC is enabled.");
            }

            if (request.Providers.Count == 0)
            {
                if (currentSettings.DisableLocalLogin)
                {
                    throw new IntegrationConfigurationException("Cannot remove all OIDC providers when standard login is disabled.");
                }
                throw new IntegrationConfigurationException("At least one OIDC provider must be configured when standard login is disabled.");
            }

            var requestIssuers = request.Providers.Select(p => p.Issuer).ToHashSet();
            var hasAdminLink = await HasAdministratorLinkAsync(requestIssuers, cancellationToken);

            if (!hasAdminLink)
            {
                throw new IntegrationConfigurationException("Standard login can only be disabled when at least one administrator has a linked OIDC identity.");
            }
        }
        else if (request.Enabled && request.Providers.Count == 0)
        {
            throw new IntegrationConfigurationException("At least one OIDC provider must be configured when OIDC is enabled.");
        }

        if (currentSettings.DisableLocalLogin && !request.Enabled)
        {
            throw new IntegrationConfigurationException("Cannot disable OIDC when standard login is disabled. Re-enable standard login first.");
        }
    }

    public async Task<IntegrationHealthResponse> GetHealthAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        return new IntegrationHealthResponse(await GetStatusResponsesAsync(cancellationToken));
    }

    public async Task<TestNotificationResponse> TestNotificationAsync(Guid actorUserId, Guid instanceId, TestNotificationRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.NotificationsSend, cancellationToken);

        var instance = await dbContext.PluginInstances.FirstOrDefaultAsync(p => p.Id == instanceId, cancellationToken);
        if (instance is null)
        {
            throw new InvalidOperationException($"Plugin instance '{instanceId}' not found.");
        }

        var outputPlugin = pluginInstanceManager.GetOutputPlugin(instanceId);
        if (outputPlugin is null)
        {
            if (await poolHostRefusals.ForInstanceAsync(instanceId, instance.PluginTypeId, cancellationToken) is { } refusal)
            {
                throw new Reeve.Application.Plugins.PluginInstanceNotPoolHostException(refusal.Message);
            }

            throw new InvalidOperationException($"Plugin instance '{instanceId}' is not loaded or available.");
        }

        var notificationSink = PluginCapabilities.Of<INotificationSink>(outputPlugin);
        if (notificationSink is null)
        {
            throw new InvalidOperationException($"Plugin instance '{instanceId}' is not a notification plugin.");
        }

        var results = await Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardRefusals.RunAsync(
            () => notificationSink.TestNotificationAsync(request.Title, request.Message, request.Level, actorUserId, cancellationToken),
            exception => new Reeve.Application.Plugins.PluginInstanceForwardRefusedException(exception.Code, exception.Message));
        var contractResults = results.Select(r => new Contracts.TestNotificationChannelResult(r.ChannelName, r.Success, r.ErrorMessage)).ToList();
        return new TestNotificationResponse(contractResults);
    }

    private async Task<IReadOnlyCollection<IntegrationSummaryResponse>> GetStatusResponsesAsync(CancellationToken cancellationToken)
    {
        var statuses = await dbContext.IntegrationStatuses
            .Where(entity => entity.Kind != null)
            .OrderBy(entity => entity.Kind)
            .Select(entity => new IntegrationSummaryResponse(entity.Kind!.Value.ToString(), entity.HealthStatus.ToString(), entity.LastSuccessfulCheckAtUtc, entity.Message))
            .ToListAsync(cancellationToken);
        var managed = oidcConfig.IsManaged ? oidcConfig.TryGet() : null;
        return statuses
            .Select(status => status.Kind == IntegrationKind.Oidc.ToString() ? OidcIntegrationStatus.Reported(status, managed) : status)
            .ToList();
    }

    private async Task UpdateStatusAsync(IntegrationKind kind, IntegrationHealthStatus healthStatus, string? healthMessage, string auditDescription, Guid actorUserId, string eventType, object metadata, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        var status = await dbContext.IntegrationStatuses.SingleAsync(entity => entity.Kind == kind, cancellationToken);
        status.Update(healthStatus, healthStatus switch
        {
            IntegrationHealthStatus.Healthy => now,
            IntegrationHealthStatus.ConfiguredNotChecked => null,
            _ => status.LastSuccessfulCheckAtUtc,
        }, healthMessage);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, eventType, "integrations", auditDescription, metadata));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private AuditEntry CreateAudit(Guid actorUserId, string eventType, string scope, string description, object metadata)
    {
        return new AuditEntry(Guid.NewGuid(), actorUserId, eventType, scope, description, JsonSerializer.Serialize(metadata), systemClock.UtcNow);
    }

    private static void ValidateOidcProviders(
        IReadOnlyCollection<OidcProviderConfigurationRequest> providers,
        IntegrationSettingsStore.StoredOidcSettings currentSettings)
    {
        var existingById = currentSettings.Providers.ToDictionary(p => p.Id);

        foreach (var provider in providers)
        {
            if (!Uri.TryCreate(provider.Issuer, UriKind.Absolute, out var issuerUri) ||
                (issuerUri.Scheme != Uri.UriSchemeHttp && issuerUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new IntegrationConfigurationException(
                    $"Provider '{provider.Name}': Issuer must be an absolute http(s) URL.");
            }

            var id = provider.Id ?? Guid.Empty;
            var hasExistingSecret = existingById.TryGetValue(id, out var existing) &&
                                    !string.IsNullOrWhiteSpace(existing.ClientSecret);
            if (string.IsNullOrWhiteSpace(provider.ClientSecret) && !hasExistingSecret)
            {
                throw new IntegrationConfigurationException(
                    $"Provider '{provider.Name}': ClientSecret is required and must not be empty.");
            }
        }
    }
}

using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Application.Plugins;

public interface IPluginManagementService
{
    Task<IReadOnlyCollection<PluginTypeResponse>> GetPluginTypesAsync(Guid actorUserId, CancellationToken ct);
    Task<IReadOnlyCollection<PluginInstanceResponse>> GetInstancesAsync(Guid actorUserId, CancellationToken ct);
    Task<IReadOnlyCollection<PluginNavEntryResponse>> GetNavigationEntriesAsync(Guid actorUserId, CancellationToken ct);
    Task<PluginInstanceResponse> GetInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct);
    Task<PluginInstanceResponse> CreateInstanceAsync(
        Guid actorUserId,
        CreatePluginInstanceRequest request,
        CancellationToken ct,
        IReadOnlyCollection<string>? additionalSensitiveFieldNames = null,
        CapabilityCaller caller = CapabilityCaller.Actor,
        OAuthClientTokenSet? oauthTokens = null);
    Task<PluginInstanceResponse> UpdateInstanceAsync(
        Guid actorUserId,
        Guid instanceId,
        UpdatePluginInstanceRequest request,
        CancellationToken ct,
        IReadOnlyCollection<string>? additionalSensitiveFieldNames = null,
        CapabilityCaller caller = CapabilityCaller.Actor,
        OAuthClientTokenSet? oauthTokens = null);
    Task<PluginInstanceRemovalNoticeResponse> GetInstanceRemovalNoticeAsync(Guid actorUserId, Guid instanceId, CancellationToken ct);
    Task<PluginInstanceDeleteResponse> DeleteInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<PluginUninstallResponse> UninstallTypeAsync(Guid actorUserId, string pluginTypeId, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<PluginInstanceResponse> SetEnabledAsync(Guid actorUserId, Guid instanceId, bool enabled, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<IntegrationResyncResponse> TriggerResyncAsync(Guid actorUserId, Guid instanceId, CancellationToken ct);
    Task<PluginReloadResponse> ReloadInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct);
    Task<PluginReloadPreviewResponse> GetReloadPreviewAsync(Guid actorUserId, Guid instanceId, CancellationToken ct);
}

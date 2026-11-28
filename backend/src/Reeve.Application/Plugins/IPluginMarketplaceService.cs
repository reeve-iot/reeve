using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Plugins;

public interface IPluginMarketplaceService
{
    Task<PluginMarketplaceSearchResponse> SearchAsync(
        Guid actorUserId,
        string? query,
        IReadOnlyCollection<string> capabilities,
        string? author,
        PluginMarketplaceSort sort,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<PluginMarketplaceDetailDto?> GetDetailAsync(
        Guid actorUserId,
        Guid repositoryId,
        CancellationToken cancellationToken);

    Task<AutoUpdateSubscriptionDto> SetAutoUpdateModeAsync(
        Guid actorUserId,
        string pluginTypeId,
        string mode,
        CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AutoUpdateSubscriptionDto?> GetAutoUpdateSubscriptionAsync(
        Guid actorUserId,
        string pluginTypeId,
        CancellationToken cancellationToken);

    Task<AutoUpdateSubscriptionDto> ApproveAutoUpdateAsync(
        Guid actorUserId,
        string pluginTypeId,
        string reviewedVersion,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AutoUpdateSubscriptionDto> RejectAutoUpdateAsync(
        Guid actorUserId,
        string pluginTypeId,
        string reviewedVersion,
        CancellationToken cancellationToken = default,
        CapabilityCaller caller = CapabilityCaller.Actor);

    Task RecordRolloutAbandonedAsync(Guid intentId, bool rollbackRequested, CancellationToken cancellationToken = default);
}

using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Plugins;

public interface IPluginPermissionsService
{
    Task<PluginPermissionsResponse> GetPermissionsAsync(
        Guid actorUserId, string pluginTypeId, CancellationToken cancellationToken = default);

    Task<PluginPermissionsResponse> UpdatePermissionsAsync(
        Guid actorUserId, string pluginTypeId,
        UpdatePluginPermissionsRequest request, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default);
}

using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class FailingGrantStore : IPluginGrantStore
{
    public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
        throw new InvalidOperationException("The grant store is unavailable.");
}

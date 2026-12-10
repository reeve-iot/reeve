using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class FixedGrantStore(IReadOnlyCollection<string> codes) : IPluginGrantStore
{
    public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
        Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>((codes, [], []));
}

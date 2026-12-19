using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Tests.Shared;

internal sealed class NoRemotePlugins : IRemotePlugins
{
    public static readonly NoRemotePlugins Instance = new();

    public static Func<IRemotePlugins> Lookup { get; } = () => Instance;

    public RemotePlugin? Find(Guid instanceId) => null;

    public IReadOnlyList<RemotePlugin> All() => [];
}

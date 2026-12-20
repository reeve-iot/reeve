using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class PooledContextReads
{
    public static Task<OAuthRefreshContext?> ReadAsync(Guid instanceId, IReevePlugin? plugin)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(instanceId).Returns(plugin);
        return new RemoteOAuthRefreshContexts(new Lazy<IPluginInstanceManager>(manager), NullLogger<RemoteOAuthRefreshContexts>.Instance)
            .ReadAsync(instanceId, CancellationToken.None);
    }
}

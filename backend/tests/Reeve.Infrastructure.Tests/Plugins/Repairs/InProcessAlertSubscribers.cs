using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

internal sealed class InProcessAlertSubscribers(IServiceProvider root) : IPooledAlertSubscribers
{
    private static readonly PooledPartsOwner NoOwner = new("in-process", "in-process.dll", "1.0.0", PluginManifestPermissions.Empty, Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.NoParts);

    public ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) =>
        (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(new HostOnly(hostServices, root), entry.Type);

    public static PluginAlertSubscriberType Entry(Type type, string owner, PluginManifestPermissions? requested = null) =>
        new(type, owner, requested ?? PluginManifestPermissions.Empty) { Pooled = NoOwner with { PluginTypeId = owner } };

    private sealed class HostOnly(IPluginHostServices host, IServiceProvider root) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IPluginHostServices))
                return host;
            if (serviceType == typeof(ILoggerFactory))
                return root.GetService(typeof(ILoggerFactory));
            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
                return root.GetService(serviceType);
            return null;
        }
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Tests.Shared;

internal sealed class InProcessAlertSubscribers(IServiceProvider root) : IPooledAlertSubscribers
{
    private static readonly PooledPartsOwner NoOwner = new("in-process", "in-process.dll", "1.0.0", PluginManifestPermissions.Empty, new PluginDeclaration(Reeve.PluginPackaging.Declarations.PluginDeclarationSchema.Current, null, new PluginPartsDescriptor([], [], [])));

    public ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) =>
        (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(new HostOnly(hostServices, root), entry.Type);

    public static async Task SeedAsync(SystemAlertBus bus, IEnumerable<PluginAlertSubscriberType> entries)
    {
        foreach (var owner in entries.GroupBy(entry => entry.OwnerPluginTypeId))
        {
            var seeded = await bus.ReplaceOwnedAsync(owner.Key, [.. owner], RegistryCommits.Immediate, CancellationToken.None);
            seeded.Result.Should().Be(AlertSubscriberReplacementResult.Replaced, seeded.Reason);
        }
    }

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

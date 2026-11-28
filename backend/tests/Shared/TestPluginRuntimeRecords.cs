using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Tests.Shared;

internal static class TestPluginRuntimeRecords
{
    internal static PluginRuntimeRecords Create(PluginRegistry? registry = null, bool bootFinished = true, bool safeMode = false)
    {
        registry ??= new PluginRegistry(
            new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-test");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(safeMode, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
        if (bootFinished)
            records.MarkBootFinished();
        return records;
    }
}

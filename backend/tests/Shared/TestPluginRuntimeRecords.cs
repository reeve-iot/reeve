using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Tests.Shared;

internal static class TestPluginRuntimeRecords
{
    internal static PluginRuntimeRecords Create(PluginRegistry? registry = null, bool bootFinished = true)
    {
        registry ??= new PluginRegistry(
            new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-test");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
        if (bootFinished)
            records.MarkBootFinished();
        return records;
    }
}

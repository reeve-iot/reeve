using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Tests.Shared;

internal static class InertPartsRegistrar
{
    public static PooledPartsRegistrar Create(
        WorkflowBlockRegistry blocks, NativeBootLedger ledger, PluginRuntimeRecords records, IAlertSubscriberSlots slots)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var assignments = new FixedPoolAssignments();
        return new PooledPartsRegistrar(
            new NoInstalledAssemblies(), TestTypeRegistry.Create(), blocks, ledger, records,
            assignments, slots, new PluginTypeActivationGate(), NullLogger<PooledPartsRegistrar>.Instance, []);
    }

    private sealed class NoInstalledAssemblies : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Resolve(string pluginTypeId) => new PluginAssemblyPathSelection.Missing(false);

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }
}

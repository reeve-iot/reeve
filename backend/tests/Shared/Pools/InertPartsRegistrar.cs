using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Bootstrap;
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
        var replicas = Substitute.For<IPoolReplicas>();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var reloader = new AutomationTriggerReloader();
        var arms = new PooledTriggerArms(() => replicas, reloader, lifetime, NullLogger<PooledTriggerArms>.Instance);
        var assignments = new FixedPoolAssignments();
        var triggers = new PooledTriggerServices(Substitute.For<IPooledScopes>(), new PooledBindings(), replicas, assignments, arms, NullLoggerFactory.Instance, new PoolFailures(TestPoolLaunches.Child()), FixedPoolHostRefusals.Never());
        return new PooledPartsRegistrar(
            new NoInstalledAssemblies(), TestTypeRegistry.Create(), blocks, new TriggerPluginRegistry([], []), reloader, ledger, records,
            new SafeModeState(false, null), triggers, assignments, slots, new PluginTypeActivationGate(), NullLogger<PooledPartsRegistrar>.Instance, []);
    }

    private sealed class NoInstalledAssemblies : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Resolve(string pluginTypeId) => new PluginAssemblyPathSelection.Missing(false);

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }
}

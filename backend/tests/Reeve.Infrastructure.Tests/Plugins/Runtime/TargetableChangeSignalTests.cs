using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class TargetableChangeSignalTests
{
    private readonly PluginRuntimeRecords _records;
    private int _signals;

    public TargetableChangeSignalTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        _records = new PluginRuntimeRecords(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new NativeBootLedger(), new SafeModeState(false, null), identity, new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>()),
            Substitute.For<ISystemClock>(), lifetime);
        _records.MarkBootFinished();
        _records.TargetableMayHaveChanged += () => _signals++;
    }

    [Fact]
    public async Task An_install_on_its_origin_signals() =>
        await Signals(b => b.PublishAsync(Install(), CancellationToken.None));

    private async Task Signals(Func<PluginInstallBroadcaster, Task> lane)
    {
        await lane(Broadcaster());

        _signals.Should().Be(1);
    }

    private static PluginInstallEvent Install() => new(Guid.NewGuid().ToString("D"), "acme", "1.0.0", "Native", "this-replica");

    private PluginInstallBroadcaster Broadcaster()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        var activator = Substitute.For<IPluginInstallActivator>();
        activator.EnsureLocalAndActivateAsync(default!, default)
            .ReturnsForAnyArgs(ActivationOutcome.Ran("1.0.0", [], null, stopping: false));
        return new PluginInstallBroadcaster(
            identity, locks, activator, NullLogger<PluginInstallBroadcaster>.Instance,
            new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            reconciler: Substitute.For<Reeve.Infrastructure.Plugins.Wasm.IWasmRegistryReconciler>(),
            runtimeRecords: _records,
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }
}

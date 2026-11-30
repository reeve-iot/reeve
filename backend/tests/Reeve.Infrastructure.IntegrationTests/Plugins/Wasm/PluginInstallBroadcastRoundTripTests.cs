using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class PluginInstallBroadcastRoundTripTests
{
    private static PluginInstallBroadcaster Replica(string id, IPluginInstallActivator activator, IClusterMutexProvider locks)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(id);
        return new PluginInstallBroadcaster(
            identity, locks, activator, NullLogger<PluginInstallBroadcaster>.Instance, Substitute.For<IClusterBus>(), activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }

    private static IClusterMutexProvider GlobalLockProvider()
    {
        var granted = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var provider = Substitute.For<IClusterMutexProvider>();
        provider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var key = (string)ci[0];
                if (!granted.TryAdd(key, 0))
                    return Task.FromResult<IClusterMutex?>(null);
                return Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>());
            });
        return provider;
    }

    [Fact]
    public async Task Apply_on_replica_B_activates_what_replica_A_installed()
    {
        var locks = GlobalLockProvider();

        var activatorB = Substitute.For<IPluginInstallActivator>();
        var replicaB = Replica("replica-B", activatorB, locks);

        var evt = new PluginInstallEvent(
            Guid.NewGuid().ToString("D"), "com.example.driver", "3.1.0", "DeviceDriver", OriginReplicaId: "replica-A");

        await replicaB.ApplyInstallAsync(evt, CancellationToken.None);

        await activatorB.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Same_event_register_activates_on_EVERY_non_origin_replica_under_a_DB_global_lock()
    {
        var locks = GlobalLockProvider();

        var activatorB = Substitute.For<IPluginInstallActivator>();
        var activatorC = Substitute.For<IPluginInstallActivator>();
        var replicaB = Replica("replica-B", activatorB, locks);
        var replicaC = Replica("replica-C", activatorC, locks);

        var evt = new PluginInstallEvent(
            Guid.NewGuid().ToString("D"), "com.example.driver", "3.1.0", "DeviceDriver", OriginReplicaId: "replica-A");

        await replicaB.ApplyInstallAsync(evt, CancellationToken.None);
        await replicaC.ApplyInstallAsync(evt, CancellationToken.None);

        await activatorB.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
        await activatorC.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
    }

    private static WasmHotInstaller NativeActivator(string dir, IPluginInstanceManager instanceManager)
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dir));
        return new WasmHotInstaller(
            Substitute.For<IWasmRegistrar>(),
            instanceManager,
            Substitute.For<IAutomationTriggerReloader>(),
            new FakeEnabledPluginInstanceIds(),
            rePull,
            Substitute.For<INativePluginTypeRegistrar>(),
            EmptyRegistry(), Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    [Fact]
    public async Task Native_apply_on_B_reloads_its_running_instances()
    {
        var locks = GlobalLockProvider();

        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-native-roundtrip-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"com.example.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");

        try
        {
            var runningOnB = Guid.NewGuid();
            var managerB = Substitute.For<IPluginInstanceManager>();
            managerB.GetRunningInstanceIds("com.example.native").Returns(new[] { runningOnB });

            var replicaB = Replica("replica-B", NativeActivator(dir, managerB), locks);

            var evt = new PluginInstallEvent(
                repoId.ToString("D"), "com.example.native", version, "Native", OriginReplicaId: "replica-A");

            await replicaB.ApplyInstallAsync(evt, CancellationToken.None);

            await managerB.Received(1).ReloadPluginInstanceWithResultAsync(runningOnB, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Native_event_reloads_on_EVERY_non_origin_replica_under_a_DB_global_lock()
    {
        var locks = GlobalLockProvider();

        var tempRoot = Path.Combine(Path.GetTempPath(), "reeve-native-roundtrip-all-" + Guid.NewGuid().ToString("N"));
        var repoId = Guid.NewGuid();
        var version = "5.0.0";
        var dir = Path.Combine(tempRoot, repoId.ToString("D"), version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"com.example.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");

        try
        {
            var runningOnB = Guid.NewGuid();
            var runningOnC = Guid.NewGuid();
            var managerB = Substitute.For<IPluginInstanceManager>();
            var managerC = Substitute.For<IPluginInstanceManager>();
            managerB.GetRunningInstanceIds("com.example.native").Returns(new[] { runningOnB });
            managerC.GetRunningInstanceIds("com.example.native").Returns(new[] { runningOnC });

            var replicaB = Replica("replica-B", NativeActivator(dir, managerB), locks);
            var replicaC = Replica("replica-C", NativeActivator(dir, managerC), locks);

            var evt = new PluginInstallEvent(
                repoId.ToString("D"), "com.example.native", version, "Native", OriginReplicaId: "replica-A");

            await replicaB.ApplyInstallAsync(evt, CancellationToken.None);
            await replicaC.ApplyInstallAsync(evt, CancellationToken.None);

            await managerB.Received(1).ReloadPluginInstanceWithResultAsync(runningOnB, Arg.Any<CancellationToken>());
            await managerC.Received(1).ReloadPluginInstanceWithResultAsync(runningOnC, Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}

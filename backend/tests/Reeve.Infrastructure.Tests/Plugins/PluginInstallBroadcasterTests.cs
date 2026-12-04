using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallBroadcasterTests
{
    private static PluginInstallBroadcaster Build(
        IPluginInstallActivator? activator = null,
        IReplicaIdentity? identity = null,
        IClusterMutexProvider? lockProvider = null,
        IWasmRegistryReconciler? reconciler = null,
        IPluginInstalledArtifactDeleter? artifactDeleter = null,
        IServiceScopeFactory? scopeFactory = null,
        ILogger<PluginInstallBroadcaster>? logger = null,
        PluginRuntimeRecords? runtimeRecords = null,
        PluginsOptions? pluginsOptions = null,
        PluginRegistry? pluginRegistry = null,
        FakeClusterBus? clusterBus = null,
        IPluginInstallGate? installGate = null,
        InstalledPluginManifestCache? manifestCache = null,
        PluginTypeActivationGate? activationGate = null,
        Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberWithdrawal? alertSubscribers = null,
        NativeBlockRetirements? blockRetirements = null,
        Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeRelease? pooledTypeRelease = null)
    {
        var replica = identity ?? Substitute.For<IReplicaIdentity>();
        if (identity is null) replica.ReplicaId.Returns("this-replica");
        return new PluginInstallBroadcaster(
            replicaIdentity: replica,
            lockProvider: lockProvider ?? Substitute.For<IClusterMutexProvider>(),
            activator: activator ?? Substitute.For<IPluginInstallActivator>(),
            logger: logger ?? NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: activationGate ?? new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: clusterBus ?? new FakeClusterBus(),
            installGate: installGate ?? new PluginInstallInFlight(),
            reconciler: reconciler,
            artifactDeleter: artifactDeleter,
            scopeFactory: scopeFactory,
            runtimeRecords: runtimeRecords ?? Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            pluginRegistry: pluginRegistry,
            manifestCache: manifestCache,
            pluginsOptions: pluginsOptions is null ? null : Options.Create(pluginsOptions),
            alertSubscribers: alertSubscribers,
            blockRetirements: blockRetirements,
            pooledTypeRelease: pooledTypeRelease);
    }

    private static PluginRuntimeRecords UnbootedRecords()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        return new PluginRuntimeRecords(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new NativeBootLedger(),
            new SafeModeState(false, null),
            identity,
            membership,
            Substitute.For<ISystemClock>(),
            Substitute.For<IHostApplicationLifetime>());
    }

    private static IServiceScopeFactory ScopeFactoryWithInstance(Guid instanceId, bool isEnabled)
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        db.PluginInstances.Add(new PluginInstance(instanceId, "virtual-devices", "Test Instance", isEnabled, DateTimeOffset.UtcNow));
        db.SaveChanges();

        return ScopeFactoryOver(db);
    }

    private static IServiceScopeFactory ScopeFactoryWithInstallations(params (string PluginTypeId, string Version)[] installations)
    {
        var records = new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords();
        foreach (var (pluginTypeId, version) in installations)
            records.Add(pluginTypeId, version);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IPluginInstallationRecords)).Returns(records);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    private static (string PluginTypeId, string Version) Installation(string pluginTypeId, string installedVersion) =>
        (pluginTypeId, installedVersion);

    private static IClusterMutexProvider GrantingLockProvider()
    {
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        return lockProvider;
    }

    private static IServiceScopeFactory ScopeFactoryOver(ReeveDbContext db)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    [Fact]
    public void A_broadcaster_without_a_cluster_bus_is_refused_at_construction()
    {
        var act = () => new PluginInstallBroadcaster(
            Substitute.For<IReplicaIdentity>(),
            Substitute.For<IClusterMutexProvider>(),
            Substitute.For<IPluginInstallActivator>(),
            NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: null!,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task Receiver_skips_events_from_its_own_replica()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(activator: activator, identity: identity);

        await broadcaster.ProcessMessageAsync(
            new PluginInstallEvent("repo", "type", "1.0.0", "Block", "replica-A"),
            CancellationToken.None);

        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task An_untargeted_install_event_is_ignored_because_the_generation_carries_installs()
    {
        var lockProvider = GrantingLockProvider();
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(activator: activator, lockProvider: lockProvider);

        await broadcaster.ProcessMessageAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B"),
            CancellationToken.None);

        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
        await lockProvider.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default);
    }

    [Fact]
    public async Task Apply_takes_the_replica_local_lock_and_activates()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");

        var lockHandle = Substitute.For<IClusterMutex>();
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(lockHandle));

        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(activator: activator, identity: identity, lockProvider: lockProvider);

        var evt = new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B");
        await broadcaster.ApplyInstallAsync(evt, CancellationToken.None);

        await lockProvider.Received(1).TryAcquireAsync(
            "plugin-install-broadcast:replica-A:repo-1:com.example.driver", Arg.Any<CancellationToken>());
        await activator.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
        await lockHandle.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task Apply_reports_busy_and_activates_nothing_when_the_replica_local_lock_is_held()
    {
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(null));
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(activator: activator, lockProvider: lockProvider);

        var outcome = await broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo", "type", "1.0.0", "Trigger", "replica-B"), CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.Busy);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task Apply_stops_before_the_activation_when_the_lock_was_lost_and_answers_busy()
    {
        var lockHandle = LostLockHandle();
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(lockHandle));
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(activator: activator, lockProvider: lockProvider);

        var outcome = await broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo", "type", "1.0.0", "Trigger", "replica-B"), CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.Busy, "a caller retries a busy answer once the replica serves");
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
        await lockHandle.Received(1).DisposeAsync();
    }

    private static IClusterMutex LostLockHandle()
    {
        var handle = Substitute.For<IClusterMutex>();
        handle.Lost.Returns(new CancellationToken(true));
        return handle;
    }

    [Fact]
    public async Task Two_distinct_replicas_BOTH_register_and_activate_the_same_install()
    {
        var granted = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var globalLock = Substitute.For<IClusterMutexProvider>();
        globalLock.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var key = (string)ci[0];
                if (!granted.TryAdd(key, 0))
                    return Task.FromResult<IClusterMutex?>(null);
                return Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>());
            });

        var identityB = Substitute.For<IReplicaIdentity>();
        identityB.ReplicaId.Returns("replica-B");
        var identityC = Substitute.For<IReplicaIdentity>();
        identityC.ReplicaId.Returns("replica-C");

        var activatorB = Substitute.For<IPluginInstallActivator>();
        var activatorC = Substitute.For<IPluginInstallActivator>();

        var replicaB = Build(activator: activatorB, identity: identityB, lockProvider: globalLock);
        var replicaC = Build(activator: activatorC, identity: identityC, lockProvider: globalLock);

        var evt = new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-A");

        await replicaB.ApplyInstallAsync(evt, CancellationToken.None);
        await replicaC.ApplyInstallAsync(evt, CancellationToken.None);

        await activatorB.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
        await activatorC.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
        granted.Keys.Should().BeEquivalentTo(new[]
        {
            "plugin-install-broadcast:replica-B:repo-1:com.example.driver",
            "plugin-install-broadcast:replica-C:repo-1:com.example.driver",
        });
    }

    [Fact]
    public async Task Apply_declines_an_install_no_installation_record_accounts_for()
    {
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(
            activator: activator,
            lockProvider: GrantingLockProvider(),
            scopeFactory: ScopeFactoryWithInstallations(Installation("com.example.other", "1.0.0")));

        var outcome = await broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "1.0.0", "DeviceDriver", "replica-B"),
            CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.Declined);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task Apply_declines_an_install_at_a_version_the_record_does_not_name()
    {
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(
            activator: activator,
            lockProvider: GrantingLockProvider(),
            scopeFactory: ScopeFactoryWithInstallations(Installation("com.example.driver", "2.0.0")));

        var outcome = await broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "1.0.0", "DeviceDriver", "replica-B"),
            CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.Declined);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task Apply_activates_an_install_at_the_version_the_record_names()
    {
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(
            activator: activator,
            lockProvider: GrantingLockProvider(),
            scopeFactory: ScopeFactoryWithInstallations(Installation("com.example.driver", "2.0.0")));

        var evt = new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B");
        await broadcaster.ApplyInstallAsync(evt, CancellationToken.None);

        await activator.Received(1).EnsureLocalAndActivateAsync(evt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_hands_the_registry_write_to_the_activator_as_a_commit()
    {
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(
            activator: activator,
            lockProvider: GrantingLockProvider(),
            scopeFactory: ScopeFactoryWithInstallations(Installation("com.example.driver", "2.0.0")));
        RegistryCommit commit = write => false;

        var evt = new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B");
        await ((IPluginTypeApplier)broadcaster).ApplyInstallAsync(evt, commit, CancellationToken.None);

        await activator.Received(1).EnsureLocalAndActivateAsync(evt, commit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_cancelled_before_boot_finished_runs_nothing_and_says_so()
    {
        var activator = Substitute.For<IPluginInstallActivator>();
        var broadcaster = Build(
            activator: activator,
            lockProvider: GrantingLockProvider(),
            scopeFactory: ScopeFactoryWithInstallations(Installation("com.example.driver", "2.0.0")),
            runtimeRecords: UnbootedRecords());

        var outcome = await broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B"),
            new CancellationToken(canceled: true));

        outcome.Calls.Should().BeEmpty();
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task Two_applies_of_one_type_never_activate_together()
    {
        var gateOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var maxRunning = 0;
        var activator = Substitute.For<IPluginInstallActivator>();
        activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                maxRunning = Math.Max(maxRunning, Interlocked.Increment(ref running));
                firstEntered.TrySetResult();
                await gateOpen.Task;
                Interlocked.Decrement(ref running);
                return ActivationOutcome.Ran("x", [], null, false);
            });
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        var broadcaster = Build(activator: activator, lockProvider: lockProvider);

        var first = broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "1.0.0", "DeviceDriver", "replica-B"), CancellationToken.None);
        await firstEntered.Task;
        var second = broadcaster.ApplyInstallAsync(
            new PluginInstallEvent("repo-1", "com.example.driver", "2.0.0", "DeviceDriver", "replica-B"), CancellationToken.None);

        second.IsCompleted.Should().BeFalse("the second waits on the type's activation gate");
        gateOpen.SetResult();
        await Task.WhenAll(first, second);

        maxRunning.Should().Be(1);
    }

    [Fact]
    public async Task A_confirmed_uninstalled_install_root_type_deletes_its_artifact_before_evicting()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = Substitute.For<IWasmRegistryReconciler>();
        wasm.IsRegisteredFromDirectory("orphan-driver", root.TypeDirectory).Returns(true);
        wasm.Evict("orphan-driver").Returns(true);
        var scopeFactory = ScopeFactoryWithTombstoneReader(state);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var broadcaster = Build(reconciler: wasm, scopeFactory: scopeFactory,
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.Received(1).TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>());
        wasm.Received(1).Evict("orphan-driver");
        Received.InOrder(() =>
        {
            deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>());
            wasm.Evict("orphan-driver");
        });
    }

    [Fact]
    public async Task An_uninstall_sweep_forgets_the_type_s_part_swap_outcomes_and_withdraws_its_alert_subscribers()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = Substitute.For<IWasmRegistryReconciler>();
        wasm.IsRegisteredFromDirectory("orphan-driver", root.TypeDirectory).Returns(true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.RecordBlocks("orphan-driver", BlockSwapOutcome.Live("1.0.0"));
        records.RecordAlertSubscribers("orphan-driver", AlertSubscriberSwapOutcome.Live("1.0.0"));
        var slots = new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots { Holding = { "orphan-driver" } };
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options, runtimeRecords: records,
            alertSubscribers: slots);

        await Sweep(broadcaster, state);

        records.Read("orphan-driver").Blocks.Should().BeNull();
        records.Read("orphan-driver").AlertSubscribers.Should().BeNull();
        slots.HoldsSlotsOf("orphan-driver").Should().BeFalse();
    }

    [Fact]
    public async Task An_uninstall_sweep_refuses_the_type_s_blocks_at_once_and_waits_for_their_runs_outside_its_locks()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = Substitute.For<IWasmRegistryReconciler>();
        wasm.IsRegisteredFromDirectory("orphan-driver", root.TypeDirectory).Returns(true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var blocks = Reeve.Tests.Shared.TestBlockRetirements.RegistryOwning("orphan-driver", "orphan.block");
        var liveRuns = new Reeve.Tests.Shared.TestBlockRetirements.ScriptedLiveRuns([]) { Gate = new TaskCompletionSource() };
        var activationGate = new PluginTypeActivationGate();
        var retirements = Reeve.Tests.Shared.TestBlockRetirements.Create(blocks, records, liveRuns, gate: activationGate);
        var removed = new TaskCompletionSource();
        records.Changed += typeId =>
        {
            if (records.Read(typeId).Retirement?.Result == BlockRetirementResult.Removed)
                removed.TrySetResult();
        };
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options, runtimeRecords: records,
            activationGate: activationGate, blockRetirements: retirements);

        var retry = await Sweep(broadcaster, state);

        retry.Should().BeFalse("the sweep finished its removal; the wait for live runs is not its work");
        retirements.RetiringOwnerOf("orphan.block").Should().Be("orphan-driver", "new starts are refused from the eviction on");
        activationGate.EntrantsFor("orphan-driver").Should().Be(0, "the wait must not hold the type's gate for up to 30 s");
        blocks.Find("orphan.block").Should().NotBeNull("the live runs have not been read yet");

        liveRuns.Gate.SetResult();
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        blocks.Find("orphan.block").Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_uninstall_sweep_releases_a_pooled_type_whether_or_not_it_has_blocks(bool withBlocks)
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = Substitute.For<IWasmRegistryReconciler>();
        wasm.IsRegisteredFromDirectory("orphan-driver", root.TypeDirectory).Returns(true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var activationGate = new PluginTypeActivationGate();
        var retirements = withBlocks
            ? Reeve.Tests.Shared.TestBlockRetirements.Create(
                Reeve.Tests.Shared.TestBlockRetirements.RegistryOwning("orphan-driver", "orphan.block"), records,
                new Reeve.Tests.Shared.TestBlockRetirements.ScriptedLiveRuns([]), gate: activationGate)
            : null;
        var scopes = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.RecordingScopes();
        using var rig = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig("orphan-driver");
        var release = rig.Release(
            new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.FakePooledTypes("orphan-driver"), scopes,
            rig.Registrar(), NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeRelease>.Instance);
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options, runtimeRecords: records,
            activationGate: activationGate, blockRetirements: retirements, pooledTypeRelease: release);

        await Sweep(broadcaster, state);

        (await scopes.Released.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be("orphan-driver");
    }

    [Fact]
    public async Task A_registration_that_committed_before_a_peer_uninstall_has_its_block_retired_by_the_sweep()
    {
        var hangGuard = TimeSpan.FromSeconds(60);
        const string blockTypeId = "pool-fixture.echo";
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        using var rig = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig("orphan-driver");
        rig.Types.Parts = (_, _, _) => Task.FromResult(
            Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.Parts(
                Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.FixtureBlock(blockTypeId)));
        var registrar = rig.Registrar([rig.Owner("orphan-driver")]);
        var liveRuns = new Reeve.Tests.Shared.TestBlockRetirements.ScriptedLiveRuns([]) { Gate = new TaskCompletionSource() };
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var retirements = Reeve.Tests.Shared.TestBlockRetirements.Create(rig.Blocks, records, liveRuns, gate: rig.Gate);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        records.Changed += typeId =>
        {
            if (records.Read(typeId).Retirement?.Result == BlockRetirementResult.Removed)
                removed.TrySetResult();
        };
        var broadcaster = UninstallSweepBroadcaster(root, state, records, rig, retirements, registrar);

        await registrar.RegisterAtBootAsync(CancellationToken.None).WaitAsync(hangGuard);
        rig.Blocks.Find(blockTypeId).Should().NotBeNull("the registration committed before the sweep began");
        await Sweep(broadcaster, state).WaitAsync(hangGuard);

        retirements.RetiringOwnerOf(blockTypeId).Should().Be("orphan-driver");
        liveRuns.Gate.SetResult();
        await removed.Task.WaitAsync(hangGuard);
        rig.Blocks.Find(blockTypeId).Should().BeNull();
    }

    [Fact]
    public async Task A_registration_still_describing_when_a_peer_uninstall_ends_registers_nothing_of_the_type()
    {
        var hangGuard = TimeSpan.FromSeconds(60);
        const string blockTypeId = "pool-fixture.echo";
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        using var rig = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig("orphan-driver");
        var describing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var describeMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Types.Parts = async (_, _, _) =>
        {
            describing.TrySetResult();
            await describeMayEnd.Task.WaitAsync(hangGuard);
            return Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.Parts(
                Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.FixtureBlock(blockTypeId));
        };
        var registrar = rig.Registrar([rig.Owner("orphan-driver")]);
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var retirements = Reeve.Tests.Shared.TestBlockRetirements.Create(
            rig.Blocks, records, new Reeve.Tests.Shared.TestBlockRetirements.ScriptedLiveRuns([]), gate: rig.Gate);
        var broadcaster = UninstallSweepBroadcaster(root, state, records, rig, retirements, registrar);

        var registration = Task.Run(() => registrar.RegisterAtBootAsync(CancellationToken.None));
        await describing.Task.WaitAsync(hangGuard);
        await Sweep(broadcaster, state).WaitAsync(hangGuard);
        describeMayEnd.SetResult();
        await registration.WaitAsync(hangGuard);

        rig.Blocks.Find(blockTypeId).Should().BeNull("the owner was forgotten before the describe ended");
        retirements.RetiringOwnerOf(blockTypeId).Should().BeNull();
    }

    private PluginInstallBroadcaster UninstallSweepBroadcaster(
        InstallRootFixture root,
        TestTombstoneReader state,
        PluginRuntimeRecords records,
        Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig rig,
        Reeve.Infrastructure.Plugins.NativeBlockRetirements retirements,
        Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar registrar)
    {
        var wasm = Substitute.For<IWasmRegistryReconciler>();
        wasm.IsRegisteredFromDirectory("orphan-driver", root.TypeDirectory).Returns(true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var release = rig.Release(
            rig.Types, new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.RecordingScopes(), registrar,
            NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeRelease>.Instance);
        return Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options, runtimeRecords: records,
            activationGate: rig.Gate, blockRetirements: retirements, pooledTypeRelease: release);
    }

    [Fact]
    public async Task A_sweep_whose_lock_was_lost_deletes_nothing_and_asks_to_be_retried()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var lostHandle = LostLockHandle();
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(lostHandle));
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: lockProvider, artifactDeleter: deleter, pluginsOptions: root.Options);

        var retry = await Sweep(broadcaster, state);

        retry.Should().BeTrue("the type is still registered and the next sweep decides again");
        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task A_type_a_newer_state_no_longer_calls_uninstalled_is_left_alone()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state, stillUninstalled: _ => false);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task An_idle_sweep_over_an_unchanged_install_root_parses_no_manifest()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var reads = new List<string>();
        var clock = new AdvanceableClock(DateTimeOffset.UnixEpoch);
        var cache = new InstalledPluginManifestCache(
            dir =>
            {
                reads.Add(dir);
                return InstalledPluginManifest.TryRead(dir);
            },
            clock);
        var state = new TestTombstoneReader();
        var broadcaster = Build(reconciler: LoadedWasm("orphan-driver", root.TypeDirectory),
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: Substitute.For<IPluginInstalledArtifactDeleter>(),
            pluginsOptions: root.Options, manifestCache: cache);

        await Sweep(broadcaster, state);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Sweep(broadcaster, state);
        reads.Should().NotBeEmpty("the cache has to parse a manifest once before it can remember it");
        reads.Clear();

        await Sweep(broadcaster, state);
        await Sweep(broadcaster, state);

        reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_directory_added_after_the_cache_settled_is_swept_on_the_next_pass()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var clock = new AdvanceableClock(DateTimeOffset.UnixEpoch);
        var cache = new InstalledPluginManifestCache(InstalledPluginManifest.TryRead, clock);
        var lateDirectory = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(root.TypeDirectory))!, "other-repo", "1.0.0");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        wasm.IsRegisteredFromDirectory("late-driver", lateDirectory).Returns(true);
        wasm.Evict("late-driver").Returns(true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("late-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var state = new TestTombstoneReader("late-driver");
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options,
            manifestCache: cache);

        await Sweep(broadcaster, state);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Sweep(broadcaster, state);
        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());

        Directory.CreateDirectory(lateDirectory);
        File.WriteAllText(Path.Combine(lateDirectory, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"late-driver","dllAssetName":"plugin.dll"}""");
        await Sweep(broadcaster, state);

        deleter.Received(1).TryDeleteInstalledArtifactsBefore("late-driver", Arg.Any<DateTimeOffset>());
        wasm.Received(1).Evict("late-driver");
    }

    [Fact]
    public async Task A_type_directory_removed_after_the_cache_settled_is_no_longer_swept()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var clock = new AdvanceableClock(DateTimeOffset.UnixEpoch);
        var cache = new InstalledPluginManifestCache(InstalledPluginManifest.TryRead, clock);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var state = new TestTombstoneReader();
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options,
            manifestCache: cache);

        await Sweep(broadcaster, state);
        clock.Advance(TimeSpan.FromSeconds(5));
        Directory.Delete(root.TypeDirectory, recursive: true);
        state.TypeIds.Add("orphan-driver");
        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task A_newer_artifact_blocks_the_eviction_and_is_not_retried()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(-1);
        var state = new TestTombstoneReader("orphan-driver");
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        var retry = await Sweep(broadcaster, state);

        wasm.DidNotReceive().Evict(Arg.Any<string>());
        retry.Should().BeFalse("a directory's time never moves back, so a later pass finds the same");
    }

    [Fact]
    public async Task A_removal_blocked_by_a_newer_artifact_says_so_at_warning()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(-1);
        var state = new TestTombstoneReader("orphan-driver");
        var logger = new CapturingLogger();
        var broadcaster = Build(reconciler: LoadedWasm("orphan-driver", root.TypeDirectory), logger: logger,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("orphan-driver"));
    }

    [Fact]
    public async Task A_removal_whose_uninstall_lock_is_busy_is_retried()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var busy = Substitute.For<IClusterMutexProvider>();
        busy.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IClusterMutex?>(null));
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: busy, artifactDeleter: deleter, pluginsOptions: root.Options);

        var retry = await Sweep(broadcaster, state);

        retry.Should().BeTrue();
        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task A_removal_deferred_while_a_local_install_holds_the_type_is_retried_and_then_finishes()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var installGate = new PluginInstallInFlight();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options, installGate: installGate);

        bool first;
        using (await installGate.EnterAsync("orphan-driver", CancellationToken.None))
            first = await Sweep(broadcaster, state);
        var second = await Sweep(broadcaster, state);

        first.Should().BeTrue();
        second.Should().BeFalse();
        wasm.Received(1).Evict("orphan-driver");
    }

    [Fact]
    public async Task A_removal_that_threw_is_retried_and_then_finishes()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver") { Fault = new InvalidOperationException("database unavailable") };
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        var first = await Sweep(broadcaster, state);
        state.Fault = null;
        var second = await Sweep(broadcaster, state);

        first.Should().BeTrue();
        second.Should().BeFalse();
        wasm.Received(1).Evict("orphan-driver");
    }

    [Fact]
    public async Task A_native_registration_only_type_is_removed_with_its_marker()
    {
        using var root = new InstallRootFixture("orphan-marker");
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        registry.MarkInstanceless("orphan-marker", "1.0.0");
        var state = new TestTombstoneReader("orphan-marker");
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-marker", Arg.Any<DateTimeOffset>()).Returns(1);
        var broadcaster = Build(pluginRegistry: registry, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.Received(1).TryDeleteInstalledArtifactsBefore("orphan-marker", Arg.Any<DateTimeOffset>());
        registry.IsInstanceless("orphan-marker").Should().BeFalse();
    }

    [Fact]
    public async Task A_registered_type_with_no_install_root_of_its_own_is_reported_at_warning()
    {
        using var root = new InstallRootFixture("orphan-driver", sameRoots: true);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        registry.MarkInstanceless("orphan-driver", "1.0.0");
        var state = new TestTombstoneReader("orphan-driver");
        var logger = new CapturingLogger();
        var broadcaster = Build(pluginRegistry: registry, logger: logger, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: Substitute.For<IPluginInstalledArtifactDeleter>(),
            pluginsOptions: root.Options);

        var retry = await Sweep(broadcaster, state);

        retry.Should().BeFalse();
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("orphan-driver"));
    }

    [Fact]
    public async Task Recent_install_uninstalled_now_uses_uninstall_time_as_artifact_cutoff()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var uninstalledUtc = DateTimeOffset.UtcNow.AddSeconds(-5);
        var state = new TestTombstoneReader("orphan-driver") { UninstalledUtc = uninstalledUtc };
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.Received(1).TryDeleteInstalledArtifactsBefore("orphan-driver", uninstalledUtc);
        wasm.Received(1).Evict("orphan-driver");
    }

    [Fact]
    public async Task Tombstone_missing_on_the_locked_recheck_prevents_delete_and_eviction()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver")
        {
            FindOverride = (_, _) => Task.FromResult<DateTimeOffset?>(null),
        };
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task A_tombstone_time_that_changed_since_the_state_was_built_prevents_delete_and_eviction()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var firstUninstall = DateTimeOffset.UtcNow.AddHours(-1);
        var state = new TestTombstoneReader("orphan-driver") { UninstalledUtc = firstUninstall };
        state.FindOverride = (_, _) => Task.FromResult<DateTimeOffset?>(firstUninstall.AddSeconds(1));
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task Sweep_rechecks_the_install_gate_after_acquiring_the_uninstall_lock()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var gate = new PluginInstallInFlight();
        IDisposable? installMarker = null;
        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                installMarker ??= await gate.EnterAsync("orphan-driver", CancellationToken.None);
                return Substitute.For<IClusterMutex>();
            });
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var state = new TestTombstoneReader("orphan-driver");
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: lockProvider, artifactDeleter: deleter, pluginsOptions: root.Options, installGate: gate);

        try
        {
            await Sweep(broadcaster, state);
            deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
            wasm.DidNotReceive().Evict(Arg.Any<string>());
        }
        finally
        {
            installMarker?.Dispose();
        }
    }

    [Fact]
    public async Task No_confirmed_uninstall_never_touches_an_artifact()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader();
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var broadcaster = Build(reconciler: LoadedWasm("orphan-driver", root.TypeDirectory),
            scopeFactory: ScopeFactoryWithTombstoneReader(state), lockProvider: GrantingLockProvider(),
            artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Tombstone_database_failure_changes_nothing()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver")
        {
            Fault = new InvalidOperationException("database unavailable"),
        };
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state), lockProvider: GrantingLockProvider(),
            artifactDeleter: deleter, pluginsOptions: root.Options);

        var act = () => Sweep(broadcaster, state);

        await act.Should().NotThrowAsync();
        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task A_failing_artifact_delete_does_not_throw_out_of_the_sweep_and_evicts_nothing()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>())
            .Returns(_ => throw new IOException("disk on fire"));
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        var act = () => Sweep(broadcaster, state);

        await act.Should().NotThrowAsync();
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task Same_install_and_bundled_root_never_deletes()
    {
        using var root = new InstallRootFixture("orphan-driver", sameRoots: true);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var state = new TestTombstoneReader("orphan-driver");
        var broadcaster = Build(reconciler: LoadedWasm("orphan-driver", root.TypeDirectory),
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Platform_owned_type_is_never_evicted_by_the_uninstall_sweep()
    {
        using var root = new InstallRootFixture(Reeve.Infrastructure.Persistence.SeedData.SeedIds.SystemPluginTypeId);
        var typeId = Reeve.Infrastructure.Persistence.SeedData.SeedIds.SystemPluginTypeId;
        var wasm = LoadedWasm(typeId, root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var state = new TestTombstoneReader(typeId);
        var broadcaster = Build(reconciler: wasm,
            scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options);

        await Sweep(broadcaster, state);

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task Orphan_sweep_does_not_evict_while_local_install_marker_is_set()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var installGate = new PluginInstallInFlight();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options,
            installGate: installGate);

        using (await installGate.EnterAsync("ORPHAN-DRIVER ", CancellationToken.None))
        {
            await Sweep(broadcaster, state);
        }

        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        wasm.DidNotReceive().Evict(Arg.Any<string>());
    }

    [Fact]
    public async Task The_sweep_waits_on_the_activation_gate_of_the_type_it_removes()
    {
        using var root = new InstallRootFixture("orphan-driver");
        var state = new TestTombstoneReader("orphan-driver");
        var wasm = LoadedWasm("orphan-driver", root.TypeDirectory);
        var deleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        deleter.TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>()).Returns(1);
        var activationGate = new PluginTypeActivationGate();
        var broadcaster = Build(reconciler: wasm, scopeFactory: ScopeFactoryWithTombstoneReader(state),
            lockProvider: GrantingLockProvider(), artifactDeleter: deleter, pluginsOptions: root.Options,
            activationGate: activationGate);

        var held = await activationGate.EnterAsync("Orphan-Driver", CancellationToken.None);
        var sweep = Sweep(broadcaster, state);

        sweep.IsCompleted.Should().BeFalse("an activation of the type holds its gate");
        deleter.DidNotReceive().TryDeleteInstalledArtifactsBefore(Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        held.Dispose();
        await sweep;
        deleter.Received(1).TryDeleteInstalledArtifactsBefore("orphan-driver", Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Install_marker_is_replica_local()
    {
        var originGate = new PluginInstallInFlight();
        var peerGate = new PluginInstallInFlight();
        using var originInstall = await originGate.EnterAsync("orphan-driver", CancellationToken.None);

        using var peerSweep = await peerGate.TryEnterSweepAsync("orphan-driver", CancellationToken.None);

        peerSweep.Should().NotBeNull("one replica's install must not mark another replica as in flight");
    }

    [Fact]
    public async Task Install_gate_wait_is_cancellable_and_releases_idle_type_state()
    {
        var gate = new PluginInstallInFlight();
        using (await gate.TryEnterSweepAsync("orphan-driver", CancellationToken.None))
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var act = async () => await gate.EnterAsync("orphan-driver", cancellation.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        gate.TrackedTypeCount.Should().Be(0, "idle type gates should be released from the per-replica index");
        using (await gate.EnterAsync("orphan-driver", CancellationToken.None))
        {
            gate.TrackedTypeCount.Should().Be(1);
        }
        gate.TrackedTypeCount.Should().Be(0);
    }

    private static Task<bool> Sweep(
        PluginInstallBroadcaster broadcaster, TestTombstoneReader state, Func<string, bool>? stillUninstalled = null) =>
        broadcaster.ReconcileOrphanedTypesAsync(state.Confirmed(), stillUninstalled ?? (_ => true), CancellationToken.None);

    private static IWasmRegistryReconciler LoadedWasm(string typeId, string directory)
    {
        var reconciler = Substitute.For<IWasmRegistryReconciler>();
        reconciler.IsRegisteredFromDirectory(typeId, directory).Returns(true);
        reconciler.Evict(typeId).Returns(true);
        return reconciler;
    }

    private static IServiceScopeFactory ScopeFactoryWithTombstoneReader(TestTombstoneReader reader)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IPluginUninstallTombstoneReader)).Returns(reader);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }

    private sealed class TestTombstoneReader(params string[] typeIds) : IPluginUninstallTombstoneReader
    {
        public HashSet<string> TypeIds { get; } = new(typeIds, StringComparer.OrdinalIgnoreCase);
        public Exception? Fault { get; set; }
        public DateTimeOffset UninstalledUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(-1);
        public Func<string, CancellationToken, Task<DateTimeOffset?>>? FindOverride { get; set; }

        public IReadOnlyDictionary<string, DateTimeOffset> Confirmed() =>
            TypeIds.ToDictionary(typeId => typeId, _ => UninstalledUtc, StringComparer.OrdinalIgnoreCase);

        public Task<DateTimeOffset?> FindConfirmedUninstallAsync(string pluginTypeId, CancellationToken cancellationToken) => FindOverride?.Invoke(pluginTypeId, cancellationToken) ?? (Fault is { } fault
            ? Task.FromException<DateTimeOffset?>(fault)
            : Task.FromResult(TypeIds.Contains(pluginTypeId) ? UninstalledUtc : (DateTimeOffset?)null));
    }

    private sealed class InstallRootFixture : IDisposable
    {
        public InstallRootFixture(string typeId, bool sameRoots = false)
        {
            var root = Path.Combine(Path.GetTempPath(), $"reeve-uninstall-{Guid.NewGuid():N}");
            var bundled = Path.Combine(root, "bundled");
            var install = sameRoots ? bundled : Path.Combine(root, "install");
            TypeDirectory = Path.Combine(install, "repo", "1.0.0");
            Directory.CreateDirectory(TypeDirectory);
            File.WriteAllText(Path.Combine(TypeDirectory, InstalledPluginManifest.FileName),
                $$"""{"pluginTypeId":"{{typeId}}","dllAssetName":"plugin.dll"}""");
            Options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = sameRoots ? null : install };
            Root = root;
        }

        private string Root { get; }
        public string TypeDirectory { get; }
        public PluginsOptions Options { get; }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class CapturingLogger : ILogger<PluginInstallBroadcaster>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}

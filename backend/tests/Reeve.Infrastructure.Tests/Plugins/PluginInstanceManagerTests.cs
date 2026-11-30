using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerTests
{
    [Fact]
    public void PluginLoadContext_with_empty_path_does_not_load_assembly()
    {
        var context = new PluginLoadContext("", "test-context");
        var loadedAssemblies = context.Assemblies;

        loadedAssemblies.Should().BeEmpty("Empty-path ALC should not have loaded any assemblies");

        context.Unload();
    }

    [Fact]
    public void PluginLoadContext_with_valid_path_can_be_unloaded()
    {
        var testAssemblyPath = typeof(IPluginFactory).Assembly.Location;
        var context = new PluginLoadContext(testAssemblyPath, "test-unload");

        var ex = Record.Exception(() => context.Unload());

        ex.Should().BeNull("Unload with valid assembly path should not throw");
    }

    [Fact]
    public void Empty_PluginLoadContext_unload_completes_without_error()
    {
        var context = new PluginLoadContext("", "test-empty-unload");

        var ex = Record.Exception(() => context.Unload());

        ex.Should().BeNull("Unload on empty ALC should not throw");
    }

    [Fact]
    public void PluginLoadContext_is_collectible()
    {
        var context = new PluginLoadContext("", "test-collectible");
        context.IsCollectible.Should().BeTrue("PluginLoadContext should be created as collectible");

        context.Unload();
    }

    [Fact]
    public void ConvertSlugToPascalCase_handles_valid_slugs()
    {
        var converter = typeof(PluginInstanceManager)
            .GetMethod("ConvertSlugToPascalCase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("ConvertSlugToPascalCase method not found");

        var result = converter.Invoke(null, new object[] { "virtual-devices" });
        result.Should().Be("VirtualDevices");

        result = converter.Invoke(null, new object[] { "zigbee2mqtt" });
        result.Should().Be("Zigbee2mqtt");

        result = converter.Invoke(null, new object[] { "single" });
        result.Should().Be("Single");
    }

    [Fact]
    public void ConvertSlugToPascalCase_rejects_empty_slug()
    {
        var converter = typeof(PluginInstanceManager)
            .GetMethod("ConvertSlugToPascalCase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("ConvertSlugToPascalCase method not found");

        var ex = Record.Exception(() => converter.Invoke(null, new object[] { "---" }));
        ex.Should().NotBeNull();
        ex.InnerException.Should().BeOfType<ArgumentException>();
    }

    [Fact]
    public void PluginLoadContext_is_collected_after_unload()
    {
        var weakRef = CreateAndUnloadContext();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        weakRef.IsAlive.Should().BeFalse("PluginLoadContext should be garbage-collected after unload");
    }

    [Fact]
    public void GetHealth_returns_faulted_with_message_when_instance_failed_to_start()
    {
        var manager = CreateMinimalManager();
        var instanceId = Guid.NewGuid();

        SetFaultedState(manager, instanceId, "test-plugin", "Connection refused");

        var health = manager.GetHealth(instanceId);

        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be("Connection refused");
    }

    [Fact]
    public void GetHealth_returns_unknown_for_instance_that_was_never_started()
    {
        var manager = CreateMinimalManager();
        var unknownId = Guid.NewGuid();

        var health = manager.GetHealth(unknownId);

        health.Status.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public async Task StopInstanceAsync_clears_faulted_state()
    {
        var manager = CreateMinimalManager();
        var instanceId = Guid.NewGuid();

        SetFaultedState(manager, instanceId, "test-plugin", "boom");

        await manager.StopInstanceAsync(instanceId, CancellationToken.None);

        var health = manager.GetHealth(instanceId);
        health.Status.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public void Fault_snapshot_lists_a_faulted_instance_and_a_secret_wait_apart_so_one_cause_is_one_entry()
    {
        var manager = CreateMinimalManager();
        var faulted = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        SetFaultedState(manager, faulted, "matter", "no module");
        SetFaultedState(manager, waiting, "esphome", "Waiting for secret reference 'ref:x': NotFound.");
        var waits = (SecretReferenceWaitTracker)typeof(PluginInstanceManager)
            .GetField("secretWaits", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        waits.RecordFailure(waiting, "ref:x", SecretProviderFailureKind.NotFound, DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

        IPluginFaultSnapshot snapshot = manager;

        snapshot.Faulted().Should().ContainSingle().Which.Should().BeEquivalentTo(new { InstanceId = faulted, PluginTypeId = "matter", Message = "no module" });
        snapshot.WaitingForSecret().Should().ContainSingle().Which.InstanceId.Should().Be(waiting);
    }

    [Fact]
    public async Task Fault_snapshot_drops_an_instance_once_it_is_stopped()
    {
        var manager = CreateMinimalManager();
        var id = Guid.NewGuid();
        SetFaultedState(manager, id, "matter", "boom");

        await manager.StopInstanceAsync(id, CancellationToken.None);

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
    }

    [Fact]
    public async Task Fault_snapshot_keeps_a_standing_fault_while_a_retry_of_it_is_in_flight_and_drops_it_when_the_retry_ends_without_one()
    {
        var manager = CreateMinimalManager();
        var id = Guid.NewGuid();
        SetFaultedState(manager, id, "matter", "no module");
        var load = new TaskCompletionSource<PluginInstanceRow?>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rows = Substitute.For<IPluginInstanceRowStore>();
        rows.LoadForStartAsync(id, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>()).Returns(_ => { entered.TrySetResult(); return load.Task; });
        typeof(PluginInstanceManager).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(field => field.FieldType == typeof(IPluginInstanceRowStore)).SetValue(manager, rows);

        var retry = manager.StartInstanceWithResultAsync(id, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        ((IPluginFaultSnapshot)manager).Faulted().Should().ContainSingle().Which.InstanceId.Should().Be(id);

        load.SetResult(null);
        await retry;

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
    }

    [Fact]
    public async Task Fault_snapshot_keeps_a_standing_fault_through_a_restart_of_that_instance_until_the_start_ends_without_one()
    {
        var manager = CreateMinimalManager();
        var id = Guid.NewGuid();
        SetFaultedState(manager, id, "matter", "no module");
        var load = new TaskCompletionSource<PluginInstanceRow?>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rows = Substitute.For<IPluginInstanceRowStore>();
        rows.LoadForStartAsync(id, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>()).Returns(_ => { entered.TrySetResult(); return load.Task; });
        typeof(PluginInstanceManager).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(field => field.FieldType == typeof(IPluginInstanceRowStore)).SetValue(manager, rows);

        var restart = manager.RestartInstanceAsync(id, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        ((IPluginFaultSnapshot)manager).Faulted().Should().ContainSingle().Which.InstanceId.Should().Be(id);

        load.SetResult(null);
        await restart;

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
    }

    private static PluginInstanceManager CreateMinimalManager(params string[] instancelessPluginTypeIds)
    {
        var manager = (PluginInstanceManager)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PluginInstanceManager));

        InitField(manager, "runningPlugins",
            new ConcurrentDictionary<Guid, (Reeve.PluginAbstractions.IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, Reeve.PluginAbstractions.IPluginFactory, Reeve.PluginAbstractions.IPluginHostServices, long)>());
        InitField(manager, "faultedPlugins",
            new ConcurrentDictionary<Guid, (string, string)>());
        InitField(manager, "abandonedCalls", new PluginAbandonedCalls());
        InitField(manager, "secretWaits", new SecretReferenceWaitTracker());
        InitField(manager, "recoveryBackoff", new PluginRecoveryBackoff());
        InitField(manager, "faultsStandingDuringAttempt", new ConcurrentDictionary<Guid, (string, string)>());
        InitField(manager, "standingFaultsGate", new object());
        InitField(manager, "_timeProvider", TimeProvider.System);
        InitField(manager, "lastStartedAtUtc", new ConcurrentDictionary<Guid, DateTimeOffset>());
        InitField(manager, "restartCounts", new ConcurrentDictionary<Guid, int>());
        InitField(manager, "lanes",
            new ConcurrentDictionary<Guid, PluginInstanceManager.InstanceLane>());
        InitField(manager, "instanceGrantedCodes",
            new ConcurrentDictionary<Guid, IReadOnlyCollection<string>>());
        InitField(manager, "instanceGrantSnapshots",
            new ConcurrentDictionary<Guid, PluginGrantSnapshot>());
        InitField(manager, "instanceRevisions",
            new ConcurrentDictionary<Guid, RunningInstanceRevision>());
        InitPrimaryCtorField(manager, "logger",
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginInstanceManager>.Instance);
        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        InitPrimaryCtorField(manager, "systemClock", systemClock);
        InitPrimaryCtorField(manager, "pluginRegistry", CreateRegistry(instancelessPluginTypeIds));
        InitPrimaryCtorField(manager, "generationGuard", Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance);
        InitPrimaryCtorField(manager, "runtimeRecords", Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(CreateRegistry(instancelessPluginTypeIds)));
        InitPrimaryCtorField(manager, "instanceRoutes", Reeve.Tests.Shared.TestPluginInstanceRoutes.Create());

        return manager;
    }

    private static PluginRegistry CreateRegistry(params string[] instancelessPluginTypeIds)
    {
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex(
                Array.Empty<Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcher>()),
            instancelessPluginTypeIds: new HashSet<string>(instancelessPluginTypeIds, StringComparer.OrdinalIgnoreCase), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        return registry;
    }

    private static void InitPrimaryCtorField(object target, string paramName, object value)
    {
        var type = target.GetType();
        var field = type.GetField(paramName, BindingFlags.NonPublic | BindingFlags.Instance)
                 ?? type.GetField($"<{paramName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        if (field is null)
        {
            field = type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(f => f.FieldType == value.GetType() || f.FieldType.IsAssignableFrom(value.GetType()));
        }
        field?.SetValue(target, value);
    }

    private static void InitField(object target, string fieldName, object value)
    {
        var field = typeof(PluginInstanceManager)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on PluginInstanceManager");
        field.SetValue(target, value);
    }

    private static void SetFaultedState(PluginInstanceManager manager, Guid instanceId, string pluginTypeId, string errorMessage)
    {
        var field = typeof(PluginInstanceManager)
            .GetField("faultedPlugins", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("faultedPlugins field not found on PluginInstanceManager");

        var dict = (ConcurrentDictionary<Guid, (string, string)>)field.GetValue(manager)!;
        dict[instanceId] = (pluginTypeId, errorMessage);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndUnloadContext()
    {
        var ctx = new PluginLoadContext("", "test-gc");
        var weakRef = new WeakReference(ctx, trackResurrection: false);
        ctx.Unload();
        return weakRef;
    }

    [Fact]
    public async Task ConcurrentStop_SameInstance_SecondCallIsNoOp()
    {
        var manager = CreateMinimalManager();
        var instanceId = Guid.NewGuid();

        var plugin = Substitute.For<IReevePlugin>();
        plugin.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        plugin.DisposeAsync().Returns(ValueTask.CompletedTask);

        var eventSink = CreateNoOpEventSink(instanceId);
        SetRunningEntry(manager, instanceId, plugin, eventSink, "test-plugin");

        var t1 = manager.StopInstanceAsync(instanceId, CancellationToken.None);
        var t2 = manager.StopInstanceAsync(instanceId, CancellationToken.None);
        await Task.WhenAll(t1, t2);

        await plugin.Received(1).StopAsync(Arg.Any<CancellationToken>());

        manager.GetHealth(instanceId).Status.Should()
            .Be(PluginHealthStatus.Unknown, "instance must not remain in runningPlugins after stop");
    }

    [Fact]
    public async Task ConcurrentStop_DifferentInstances_RunInParallel()
    {
        var manager = CreateMinimalManager();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        var barrier = new SemaphoreSlim(0, 1);
        var plugin1 = Substitute.For<IReevePlugin>();
        var plugin2 = Substitute.For<IReevePlugin>();

        plugin1.StopAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { barrier.Release(); return Task.CompletedTask; });
        plugin1.DisposeAsync().Returns(ValueTask.CompletedTask);

        plugin2.StopAsync(Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await barrier.WaitAsync(TimeSpan.FromSeconds(5));
            });
        plugin2.DisposeAsync().Returns(ValueTask.CompletedTask);

        SetRunningEntry(manager, id1, plugin1, CreateNoOpEventSink(id1), "plugin-1");
        SetRunningEntry(manager, id2, plugin2, CreateNoOpEventSink(id2), "plugin-2");

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var t1 = manager.StopInstanceAsync(id1, cts.Token);
        var t2 = manager.StopInstanceAsync(id2, cts.Token);

        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void SetRunningEntry(
        PluginInstanceManager manager,
        Guid instanceId,
        IReevePlugin plugin,
        InfrastructureDeviceEventSink eventSink,
        string pluginTypeId)
    {
        var field = typeof(PluginInstanceManager)
            .GetField("runningPlugins", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("runningPlugins field not found");

        var dict = (ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>)field.GetValue(manager)!;
        dict[instanceId] = (plugin, eventSink, pluginTypeId, null, string.Empty, Substitute.For<IPluginFactory>(), Substitute.For<IPluginHostServices>(), 1L);
    }

    private static InfrastructureDeviceEventSink CreateNoOpEventSink(Guid instanceId)
    {
        var scopeFactory = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var scope = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScope>();
        var services = Substitute.For<IServiceProvider>();
        var clock = Substitute.For<Reeve.Application.Abstractions.ISystemClock>();
        services.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        services.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        scope.ServiceProvider.Returns(services);
        scopeFactory.CreateScope().Returns(scope);
        var deviceStateFeed = (InfrastructureDeviceStateFeed)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(InfrastructureDeviceStateFeed));
        var typedStateFeed = (InfrastructureTypedDeviceStateFeed)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(InfrastructureTypedDeviceStateFeed));
        var deviceEventFeed = (InfrastructureDeviceEventFeed)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(InfrastructureDeviceEventFeed));
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<InfrastructureDeviceEventSink>.Instance;

        return new InfrastructureDeviceEventSink(
            instanceId,
            scopeFactory,
            IngestViewCaching.Standalone(clock),
            deviceStateFeed,
            typedStateFeed,
            deviceEventFeed,
            clock,
            logger,
            "test-plugin");
    }

    [Fact]
    public void SelectInstancesNeedingRecovery_picks_faulted_and_unregistered_but_not_running()
    {
        var manager = CreateMinimalManager();

        var faultedId = Guid.NewGuid();
        var neverStartedId = Guid.NewGuid();
        var runningId = Guid.NewGuid();

        SetFaultedState(manager, faultedId, "racer-plugin", "23505 duplicate key on IX_device_capabilities");

        var runningPlugin = Substitute.For<IReevePlugin>();
        runningPlugin.GetHealth().Returns(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow));
        SetRunningEntry(manager, runningId, runningPlugin, CreateNoOpEventSink(runningId), "ok-plugin");

        var enabled = new[]
        {
            (faultedId, "racer-plugin"),
            (neverStartedId, "instanced-plugin"),
            (runningId, "ok-plugin"),
        };

        var needingRecovery = manager.SelectInstancesNeedingRecovery(enabled);

        needingRecovery.Should().BeEquivalentTo(new[] { faultedId, neverStartedId },
            "a faulted instance AND a never-registered enabled instance must be retried, so the replica is "
            + "not permanently command-dead; a running instance must be left alone");
        needingRecovery.Should().NotContain(runningId, "a healthy running instance must never be re-started");

        manager.GetHealth(faultedId).Status.Should().Be(PluginHealthStatus.Faulted,
            "a not-actually-running instance must not be reported Healthy");
        manager.GetHealth(faultedId).Status.Should().NotBe(PluginHealthStatus.Healthy);
        manager.GetHealth(runningId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_running_plugin_whose_health_getter_throws_reads_unhealthy_on_every_health_path()
    {
        var manager = CreateMinimalManager();
        var throwingId = Guid.NewGuid();
        var healthyId = Guid.NewGuid();
        var throwing = Substitute.For<IReevePlugin>();
        throwing.GetHealth().Returns(_ => throw new NullReferenceException());
        var healthy = Substitute.For<IReevePlugin>();
        healthy.GetHealth().Returns(new PluginHealthReport(PluginHealthStatus.Healthy, "Ready.", DateTimeOffset.UtcNow));
        SetRunningEntry(manager, throwingId, throwing, CreateNoOpEventSink(throwingId), "broken-plugin");
        SetRunningEntry(manager, healthyId, healthy, CreateNoOpEventSink(healthyId), "ok-plugin");

        var listed = await ((IPluginFaultSnapshot)manager).HealthOfAsync([throwingId, healthyId, Guid.NewGuid()], CancellationToken.None);

        listed.Should().BeEquivalentTo(new[]
        {
            new Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus(throwingId, "Unhealthy", "The plugin's health getter threw NullReferenceException."),
            new Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus(healthyId, "Healthy", "Ready."),
        });
        manager.GetHealth(throwingId).Status.Should().Be(PluginHealthStatus.Unhealthy);
        manager.GetHealthSnapshot(throwingId).CurrentHealth.Should().Be(PluginHealthStatus.Unhealthy);
    }

    [Fact]
    public void Secret_wait_reports_the_reference_and_retries_only_when_backoff_is_due()
    {
        var manager = CreateMinimalManager();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(_ => clock.GetUtcNow());
        InitPrimaryCtorField(manager, "systemClock", systemClock);
        var instanceId = Guid.NewGuid();
        const string reference = "ref:vault:home/db#password";
        var waits = (SecretReferenceWaitTracker)typeof(PluginInstanceManager)
            .GetField("secretWaits", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        var waiting = waits.RecordFailure(instanceId, reference, SecretProviderFailureKind.NotFound, clock.GetUtcNow());
        var reason = waiting.State.Reason;
        reason.Should().Contain(reference).And.Contain("NotFound");

        manager.GetHealth(instanceId).Should().BeEquivalentTo(
            new Reeve.PluginAbstractions.PluginHealthReport(Reeve.PluginAbstractions.PluginHealthStatus.Degraded, reason, clock.GetUtcNow()));
        manager.SelectInstancesNeedingRecovery([(instanceId, "test-plugin")]).Should().BeEmpty();

        clock.Advance(SecretReferenceRetryPolicy.DelayForAttempt(1));
        manager.SelectInstancesNeedingRecovery([(instanceId, "test-plugin")]).Should().ContainSingle().Which.Should().Be(instanceId);
        waits.Clear(instanceId).Should().BeTrue("a successful resolution clears the wait before the plugin starts");
        manager.GetHealth(instanceId).Status.Should().Be(Reeve.PluginAbstractions.PluginHealthStatus.Unknown);
    }

    [Fact]
    public void Secret_reference_retry_backoff_grows_and_stops_at_five_minutes()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var waits = new SecretReferenceWaitTracker();
        var instanceId = Guid.NewGuid();
        const string reference = "ref:vault:home/db#password";
        var delays = new List<TimeSpan>();

        for (var attempt = 1; attempt <= 12; attempt++)
        {
            var failure = waits.RecordFailure(instanceId, reference, SecretProviderFailureKind.NotFound, clock.GetUtcNow());
            failure.ReasonChanged.Should().Be(attempt == 1);
            waits.TryGet(instanceId, out var state).Should().BeTrue();
            state.Reference.Should().Be(reference);
            state.Reason.Should().Be($"Waiting for secret reference '{reference}': NotFound.");
            state.Should().Be(failure.State);
            var delay = state.RetryAtUtc - clock.GetUtcNow();
            delays.Add(delay);
            waits.IsRetryDue(instanceId, clock.GetUtcNow() + delay - TimeSpan.FromTicks(1)).Should().BeFalse();
            waits.IsRetryDue(instanceId, clock.GetUtcNow() + delay).Should().BeTrue();
            clock.Advance(delay);
        }

        delays.Take(9).Zip(delays.Skip(1).Take(8)).Should().NotBeEmpty().And.OnlyContain(pair => pair.Second > pair.First);
        delays[8].Should().Be(TimeSpan.FromMinutes(5));
        delays.Skip(8).Should().NotBeEmpty().And.OnlyContain(delay => delay == TimeSpan.FromMinutes(5));

        waits.Clear(instanceId).Should().BeTrue("a resolved reference clears its waiting state");
        waits.IsRetryDue(instanceId, clock.GetUtcNow()).Should().BeTrue("the recovered instance can be selected for start");
    }

    [Fact]
    public void SelectInstancesNeedingRecovery_skips_enabled_instanceless_but_keeps_faulted_instanced()
    {
        const string instancelessType = "workflow-block-only";
        const string instancedType = "device-driver";
        var manager = CreateMinimalManager(instancelessType);

        var instancelessId = Guid.NewGuid();
        var faultedInstancedId = Guid.NewGuid();

        SetFaultedState(manager, faultedInstancedId, instancedType, "transient discovery race");

        var enabled = new[]
        {
            (instancelessId, instancelessType),
            (faultedInstancedId, instancedType),
        };

        var needingRecovery = manager.SelectInstancesNeedingRecovery(enabled);

        needingRecovery.Should().NotContain(instancelessId,
            "an enabled INSTANCELESS (registration-only) type never enters runningPlugins by design and must "
            + "not be perpetually re-selected — that produced the misleading recovery WARNING every sweep");
        needingRecovery.Should().Contain(faultedInstancedId,
            "a genuinely-faulted INSTANCED type is the real strand and must still be retried");
        needingRecovery.Should().BeEquivalentTo(new[] { faultedInstancedId });
    }

    [Fact]
    public void BuiltInInstancelessPluginTypeIds_includes_the_seeded_system_type()
    {
        PluginRegistry.BuiltInInstancelessPluginTypeIds.Should().Contain(SeedIds.SystemPluginTypeId,
            "the permanently-seeded 'system' attribution instance ships no runnable IPluginFactory, so its "
            + "type MUST be instanceless — otherwise the recovery sweep tries to start it and throws every sweep");
    }

    [Fact]
    public void SelectInstancesNeedingRecovery_skips_the_seeded_code_owned_system_instance()
    {
        var manager = CreateMinimalManager(PluginRegistry.BuiltInInstancelessPluginTypeIds.ToArray());

        var enabled = new[] { (SeedIds.SystemPluginInstanceId, SeedIds.SystemPluginTypeId) };

        var needingRecovery = manager.SelectInstancesNeedingRecovery(enabled);

        needingRecovery.Should().BeEmpty(
            "the code-owned 'system' type is instanceless (no runnable factory) and must never be selected "
            + "for recovery — otherwise every sweep logs a spurious 'Plugin type system is not loaded' ERROR");
    }

    [Fact]
    public void Two_plugins_loaded_in_separate_ALCs_can_use_different_versions_of_dependencies()
    {
        var baseDir = AppContext.BaseDirectory;
#if DEBUG
        var config = "Debug";
#else
        var config = "Release";
#endif
        var plugin1Path = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithJson12", "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithJson12.dll"));
        var plugin2Path = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Fixtures", "PluginWithJson13", "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithJson13.dll"));

        var ctx1 = new PluginLoadContext(plugin1Path, "plugin-v1");
        var ctx2 = new PluginLoadContext(plugin2Path, "plugin-v2");

        var asm1 = ctx1.LoadFromAssemblyName(new System.Reflection.AssemblyName("Newtonsoft.Json"));
        var asm2 = ctx2.LoadFromAssemblyName(new System.Reflection.AssemblyName("Newtonsoft.Json"));

        asm1.Should().NotBeSameAs(asm2, "each ALC must produce a distinct Assembly instance for its own dependency");

        asm1.GetName().Version.Should().NotBeNull();
        asm2.GetName().Version.Should().NotBeNull();

        asm1.GetName().Version!.Major.Should().Be(12);
        asm2.GetName().Version!.Major.Should().Be(13);

        ctx1.Unload();
        ctx2.Unload();
    }
}

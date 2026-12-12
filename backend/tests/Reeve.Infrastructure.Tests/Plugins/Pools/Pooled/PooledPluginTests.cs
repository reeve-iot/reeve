using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Reload;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using System.Diagnostics.Metrics;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPluginTests
{
    private const string Source = "dev-1";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_factory_answers_its_metadata_from_the_descriptor()
    {
        await using var rig = await PooledRig.StartAsync();

        var factory = rig.Factory;

        factory.PluginTypeId.Should().Be("pool-fixture");
        factory.DisplayName.Should().Be("Pool fixture");
        factory.Description.Should().Be(rig.Descriptor.Factory!.Description);
        factory.Category.Should().Be(PluginCategory.InputOutput);
        factory.ConfigurationSchema.Select(field => field.Name).Should().Equal("mode", "token");
        factory.DiscoveryMatchers.Should().ContainSingle().Which.Type.Should().Be("mdns");
        factory.RequestedPermissions.Should().Equal("devices.read", "http.outbound");
        factory.RequestedDeviceTypes.Should().Equal("Switch");
        factory.RequestedHosts.Should().Equal("example.org");
        factory.TryGetCapability<IInputPlugin>().Should().BeNull();
        factory.TryGetCapability<IReevePlugin>().Should().BeNull();
    }

    [Fact]
    public async Task Creating_a_plugin_makes_no_pool_call()
    {
        await using var rig = await PooledRig.StartAsync();

        var instance = rig.NewInstance();

        rig.Calls.Targets.Should().BeEmpty();
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();
        instance.Binding.Should().BeNull();
    }

    private const string SecondPool = "second";

    [Fact]
    public async Task An_instance_of_a_type_assigned_to_the_second_pool_binds_there_and_creates_in_that_pool_only()
    {
        await using var rig = await PooledRig.StartAsync();
        var second = await rig.AddPoolAsync(SecondPool);
        rig.Assignments.Assign(PooledRig.FixtureTypeId, SecondPool);
        var instance = rig.NewInstance();

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        instance.Plugin.PoolId.Should().Be(SecondPool);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(instance.InstanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
        second.Calls.Targets.Should().Contain(LifecycleTargets.Create);
        rig.Calls.Targets.Should().NotContain(LifecycleTargets.Create);
    }

    [Fact]
    public async Task An_instance_of_a_type_with_no_assignment_binds_in_the_default_pool_while_a_second_pool_is_published()
    {
        await using var rig = await PooledRig.StartAsync();
        var second = await rig.AddPoolAsync(SecondPool);
        var instance = rig.NewInstance();

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        instance.Plugin.PoolId.Should().Be(PoolIds.Default);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(instance.InstanceId);
        rig.Calls.Targets.Should().Contain(LifecycleTargets.Create);
        second.Calls.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_in_a_pool_that_connects_from_outside_with_no_replica_fails_at_once_naming_that_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        rig.Assignments.Assign(PooledRig.FixtureTypeId, "ghost");
        var instance = rig.NewInstance();
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard));

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain("the pool 'ghost' is not connected").And.NotContain("default pool").And.NotContain("within");
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "no wait was started");
        rig.Calls.Targets.Should().BeEmpty();
        instance.Plugin.PoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_start_in_the_default_pool_with_no_replica_still_waits_the_pool_comes_up_budget()
    {
        await using var rig = await PooledRig.StartAsync();
        var never = new NeverPublishedReplicas();
        var factory = PooledFactories.Of(
            rig.Descriptor, PoolFixtureAssemblies.PathOf("PluginForPool"), never, new PoolCalls(() => never, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, rig.Handles, 10_000,
            assignments: rig.Assignments);
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var starting = plugin.StartAsync(CancellationToken.None);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, waits + 1).WaitAsync(HangGuard);
        starting.IsCompleted.Should().BeFalse("the start waits for the pool");
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => starting.WaitAsync(HangGuard));

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain("the pool 'default' is not running").And.Contain("within 20 s");
        failure.AwayPoolId.Should().Be(PoolIds.Default);
        plugin.PoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_start_in_the_default_pool_that_connects_with_no_replica_fails_at_once_naming_that_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var never = new NeverPublishedReplicas();
        var factory = PooledFactories.Of(
            rig.Descriptor, PoolFixtureAssemblies.PathOf("PluginForPool"), never, new PoolCalls(() => never, TestPoolLaunches.None()), rig.Bindings, rig.Time,
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, rig.Handles, 10_000,
            assignments: rig.Assignments);
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard));

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain($"the pool '{PoolIds.Default}' is not connected").And.NotContain("within");
        failure.AwayPoolId.Should().Be(PoolIds.Default);
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "no wait was started");
        plugin.PoolId.Should().BeNull();
    }

    [Fact]
    public async Task The_judgement_of_a_reload_describes_the_type_in_the_assigned_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var second = await rig.AddPoolAsync(SecondPool);
        rig.Assignments.Assign(PooledRig.FixtureTypeId, SecondPool);
        var factory = rig.FactoryOf(rig.Descriptor, RealVerification(rig));

        await factory.VerifyAsync(CancellationToken.None).WaitAsync(HangGuard);

        second.Calls.Targets.Should().Contain(LifecycleTargets.Describe);
        rig.Calls.Targets.Should().NotContain(LifecycleTargets.Describe);
    }

    [Fact]
    public async Task The_judgement_of_a_reload_describes_a_type_with_no_assignment_in_the_default_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var second = await rig.AddPoolAsync(SecondPool);
        var factory = rig.FactoryOf(rig.Descriptor, RealVerification(rig));

        await factory.VerifyAsync(CancellationToken.None).WaitAsync(HangGuard);

        rig.Calls.Targets.Should().Contain(LifecycleTargets.Describe);
        second.Calls.Targets.Should().NotContain(LifecycleTargets.Describe);
    }

    private static PooledTypeVerification RealVerification(PooledRig rig)
    {
        var provider = new ServiceCollection().AddSingleton(Substitute.For<IAuditWriter>()).BuildServiceProvider();
        return new PooledTypeVerification(TimeProvider.System, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), InertFileOffers.Instance, () => TestPluginRuntimeRecords.Create(), provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<PooledTypeVerification>.Instance);
    }

    [Fact]
    public async Task A_plugin_assigned_elsewhere_after_it_bound_answers_the_assigned_pool_and_not_before()
    {
        await using var rig = await PooledRig.StartAsync();
        await rig.AddPoolAsync(SecondPool);
        var instance = rig.NewInstance();
        instance.Plugin.AssignedElsewhere().Should().BeNull("a plugin that has not bound has no pool to differ from");

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        instance.Plugin.AssignedElsewhere().Should().BeNull("the plugin is bound in the pool its type is assigned to");
        rig.Assignments.Assign(PooledRig.FixtureTypeId, SecondPool);

        instance.Plugin.AssignedElsewhere().Should().Be(SecondPool);
    }

    [Fact]
    public async Task Start_creates_and_starts_the_plugin_in_the_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();

        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>();
        await input!.SendDeviceCommandAsync(Source, "echo", "{\"on\":true}", CancellationToken.None);

        instance.Binding.Should().NotBeNull();
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(instance.InstanceId);
        await instance.Events.Received(1).DeviceStateChangedAsync(Source, "{\"on\":true}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Capabilities_follow_the_created_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();

        await instance.Plugin.StartAsync(CancellationToken.None);

        var input = instance.Plugin.TryGetCapability<IInputPlugin>();
        var sink = instance.Plugin.TryGetCapability<INotificationSink>();
        input.Should().NotBeNull();
        input!.SupportsTypedCommands.Should().BeTrue();
        input.SupportsRedescribe.Should().BeTrue();
        sink.Should().NotBeNull();
        instance.Plugin.TryGetCapability<IOutputPlugin>().Should().BeSameAs(sink);
        instance.Plugin.TryGetCapability<IReevePlugin>().Should().BeSameAs(instance.Plugin);
        instance.Plugin.TryGetCapability<IPluginDrainable>().Should().BeOfType<PooledDrainable>();
        instance.Plugin.Has(InstanceContracts.Drain).Should().BeTrue();
        instance.Plugin.Has(InstanceContracts.Input).Should().BeTrue();
        instance.Plugin.Has(InstanceContracts.InputTypedCommands).Should().BeTrue();
        instance.Plugin.Has(InstanceContracts.NotificationSink).Should().BeTrue();
        instance.Plugin.Has(InstanceContracts.PeerCalls).Should().BeFalse();
        foreach (var contract in new[] { InstanceContracts.Views, InstanceContracts.Navigation, InstanceContracts.Actions, InstanceContracts.Diagnostics, InstanceContracts.DiagnosticsView, InstanceContracts.Discovery, InstanceContracts.Onboarding, InstanceContracts.HttpEndpoint, InstanceContracts.SourceRemoval })
        {
            instance.Plugin.Has(contract).Should().BeTrue(contract);
        }

        instance.Plugin.Facts.Should().BeEquivalentTo(new InstanceFacts("fixture-mdns", "fixture-kind", "Fixture onboarding", [], 0, FixtureVersion()));
        instance.Plugin.Menu.Current.Views.Should().ContainSingle().Which.ViewId.Should().Be("status");
    }

    private static string? FixtureVersion() =>
        System.Diagnostics.FileVersionInfo.GetVersionInfo(PoolFixtureAssemblies.PathOf("PluginForPool")).ProductVersion;

    [Fact]
    public async Task The_binding_is_null_until_the_start_answered_and_is_the_ended_one_after_a_loss()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Plugin.Binding.Should().BeNull();

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        var bound = instance.Plugin.Binding;
        bound.Should().NotBeNull().And.BeSameAs(instance.Binding);
        bound!.Ended.IsCancellationRequested.Should().BeFalse();

        await rig.LoseReplica().WaitAsync(HangGuard);
        rig.Bindings.UnbindReplica(rig.ReplicaId);

        instance.Plugin.Binding.Should().BeSameAs(bound);
        bound.Ended.IsCancellationRequested.Should().BeTrue();

        await instance.Plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);
        instance.Plugin.Binding.Should().BeNull();
    }

    [Fact]
    public async Task The_binding_stays_null_when_the_start_failed()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("start", "throw"));

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(HangGuard);
        instance.Plugin.Binding.Should().BeNull();
    }

    [Fact]
    public async Task A_plugin_that_implements_no_optional_contract_exposes_none()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewBareInstance();

        await instance.Plugin.StartAsync(CancellationToken.None);

        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();
        instance.Plugin.TryGetCapability<IOutputPlugin>().Should().BeNull();
        instance.Plugin.TryGetCapability<INotificationSink>().Should().BeNull();
        InstanceContracts.All.Should().OnlyContain(contract => !instance.Plugin.Has(contract));
        instance.Plugin.Facts.Should().BeEquivalentTo(new InstanceFacts(null, null, null, null, null, FixtureVersion()));
        instance.Plugin.Menu.Current.Should().BeEquivalentTo(new InstanceMenu(null, null, null, []));
    }

    [Fact]
    public async Task A_start_that_fails_in_the_plugin_throws_with_the_plugins_message_and_unbinds_the_instance()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("start", "throw"), ("probe", probe.Path));

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        var failure = await start.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Which.Message.Should().Contain("start refused");
        instance.Binding.Should().BeNull();
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        probe.Lines().Should().Contain("disposed");
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();
    }

    [Fact]
    public async Task The_log_of_a_start_that_fails_reaches_the_instance()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("start", "logthrow"), ("dispose-emit", "log"));

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<PooledPluginCallException>();
        await Spin.UntilAsync(
            () => instance.Logger.Entries.Any(entry => entry.Message == "fixture start failing")
                && instance.Logger.Entries.Any(entry => entry.Message == "fixture dispose line"),
            HangGuard,
            "the entries the plugin wrote while it failed to start and while it was disposed never reached the instance's logger");
    }

    [Fact]
    public async Task A_failed_start_disposes_the_instance_in_the_pool_before_it_unbinds()
    {
        using var probe = new ProbeFile();
        var cleanup = new ObservingCleanup(() => probe.Lines().Contains("disposed"));
        await using var rig = await PooledRig.StartAsync(cleanup: cleanup);
        var instance = rig.NewInstance(("start", "throw"), ("probe", probe.Path), ("dispose-emit", "event"));

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<PooledPluginCallException>();
        cleanup.Observed.Should().Equal(true);
        await instance.Events.Received(1).DeviceStateChangedAsync("dispose-1", "{\"n\":1}", Arg.Any<CancellationToken>());
        instance.Binding.Should().BeNull();
    }

    private static async Task WithinGuardAsync(Task task, string what)
    {
        try
        {
            await task.WaitAsync(HangGuard);
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            throw new TimeoutException($"{what} did not end within {HangGuard}.");
        }
    }

    [Fact]
    public async Task A_start_cancelled_after_the_pool_answered_it_ends_cancelled_and_unbinds_before_the_dispose()
    {
        using var probe = new ProbeFile();
        var cleanup = new ObservingCleanup(() => probe.Lines().Contains("disposed"));
        await using var rig = await PooledRig.StartAsync(cleanup: cleanup);
        var instance = rig.NewInstance(("probe", probe.Path), ("dispose-emit", "event"));
        using var cancellation = new CancellationTokenSource();
        rig.Calls.OnAnswered(LifecycleTargets.Start, () => cancellation.Cancel());

        var start = () => instance.Plugin.StartAsync(cancellation.Token);

        await WithinGuardAsync(start.Should().ThrowAsync<OperationCanceledException>(), "The cancelled start");
        cleanup.Observed.Should().Equal(false);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        instance.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
        instance.Binding.Should().BeNull();
        instance.Events.ReceivedCalls().Should().BeEmpty();
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();
    }

    [Fact]
    public async Task A_start_that_succeeded_keeps_accepting_host_calls_after_its_token_is_cancelled()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        using var cancellation = new CancellationTokenSource();
        await WithinGuardAsync(instance.Plugin.StartAsync(cancellation.Token), "The start");

        await cancellation.CancelAsync();

        instance.Binding.Should().NotBeNull();
        await WithinGuardAsync(
            rig.FromPoolAsync(
                BaselineTargets.DeviceEvent,
                DeviceEventRequest.Create(instance.InstanceId, DeviceEventRequest.Removed, Source),
                PoolPluginJson.Default.DeviceEventRequest),
            "The device event of the pool");
        await instance.Events.Received(1).DeviceRemovedAsync(Source, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_whose_health_getter_throws_at_start_is_running_and_unhealthy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("health", "throw"));

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        var health = instance.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Message.Should().Contain(nameof(InvalidOperationException));
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().NotBeNull();
    }

    [Fact]
    public async Task A_start_cancelled_by_its_caller_ends_promptly()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("start", "hang"));
        using var cancellation = new CancellationTokenSource();

        var start = instance.Plugin.StartAsync(cancellation.Token);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        await cancellation.CancelAsync();

        var failure = async () => await start.WaitAsync(HangGuard);
        await failure.Should().ThrowAsync<OperationCanceledException>();
        instance.Binding.Should().BeNull();
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
    }

    [Fact]
    public async Task Stop_and_dispose_reach_the_plugin_and_unbind_the_instance()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path));
        await instance.Plugin.StartAsync(CancellationToken.None);

        await instance.Plugin.StopAsync(CancellationToken.None);
        probe.Lines().Should().Contain("stopped");
        instance.Binding.Should().NotBeNull();

        await instance.Plugin.DisposeAsync();

        probe.Lines().Should().Contain("disposed");
        instance.Binding.Should().BeNull();
        instance.Plugin.TryGetCapability<IInputPlugin>().Should().BeNull();
    }

    [Fact]
    public async Task A_notification_reaches_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var sink = instance.Plugin.TryGetCapability<INotificationSink>()!;

        await sink.SendNotificationAsync("hello", "world", "info", null, CancellationToken.None);
        var tests = await sink.TestNotificationAsync("hello", "world", null, null, CancellationToken.None);

        await instance.Events.Received(1).DeviceStateChangedAsync("notifications", "{\"title\":\"hello\",\"message\":\"world\"}", Arg.Any<CancellationToken>());
        tests.Should().ContainSingle().Which.Should().Be(new NotificationChannelResult("fixture", true, null));
    }

    [Fact]
    public async Task A_notification_that_fails_in_the_plugin_throws()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var sink = instance.Plugin.TryGetCapability<INotificationSink>()!;

        var send = () => sink.SendNotificationAsync("fail", "world", null, null, CancellationToken.None);

        var failure = await send.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Which.Message.Should().Contain("notification refused");
    }

    [Fact]
    public async Task A_host_call_made_while_the_plugin_is_being_created_reaches_the_backend()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("ctor-event", "1"));

        await instance.Plugin.StartAsync(CancellationToken.None);

        await instance.Events.Received(1).DeviceStateChangedAsync("ctor-1", "{\"n\":1}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refused_create_leaves_no_binding()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        var request = new CreateInstanceRequest(instance.InstanceId, Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant(PooledRig.FixtureTypeId, PoolFixtureAssemblies.PathOf("PluginForPool"), "sha", rig.ReplicaId.Value.ToString("D"), [], true, [], 0, [], null, 10_000, null));
        await rig.Calls.CallAsync(
            LifecycleTargets.Create, request, PoolPluginJson.Default.CreateInstanceRequest,
            PoolPluginJson.Default.CreateInstanceResponse, new PoolCallOptions(), CancellationToken.None);

        var start = () => instance.Plugin.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceExists);
        instance.Binding.Should().BeNull();
    }

    [Fact]
    public async Task A_command_that_never_returns_fails_at_the_call_deadline()
    {
        await using var rig = await PooledRig.StartAsync(new PoolSessionOptions { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) });
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;

        var command = input.SendDeviceCommandAsync(Source, "hang", "{}", CancellationToken.None);
        await rig.Calls.WaitForCallAsync(InputTargets.Command);
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call);
        rig.Time.Advance(PoolDeadlines.Call);

        await Assert.ThrowsAsync<TimeoutException>(() => command).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_typed_command_reaches_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;

        await input.SendDeviceCommandAsync(Source, DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true)), CancellationToken.None);

        await instance.Events.Received(1).DeviceStateChangedAsync(
            Source,
            Arg.Is<CanonicalDevice>(state => state is SwitchDevice && ((SwitchDevice)state).Channels[0].IsOn),
            null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_typed_command_the_plugin_does_not_support_throws_not_supported()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("typed", "unsupported"));
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;

        var send = () => input.SendDeviceCommandAsync(Source, DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true)), CancellationToken.None);

        await send.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task A_redescribe_answer_becomes_the_matching_result()
    {
        await using var rig = await PooledRig.StartAsync();
        var described = rig.NewInstance(("redescribe", "described"));
        var refused = rig.NewInstance();
        await described.Plugin.StartAsync(CancellationToken.None);
        await refused.Plugin.StartAsync(CancellationToken.None);

        var describedResult = await described.Plugin.TryGetCapability<IInputPlugin>()!.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);
        var refusedResult = await refused.Plugin.TryGetCapability<IInputPlugin>()!.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);

        describedResult.Should().BeOfType<RedescribeResult.Described>().Which.Devices.Should().ContainSingle().Which.SourceId.Should().Be(Source);
        refusedResult.Should().BeOfType<RedescribeResult.NotSupported>().Which.Reason.Should().Contain("describes nothing");
    }

    [Fact]
    public async Task A_resync_reaches_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path));
        await instance.Plugin.StartAsync(CancellationToken.None);

        await instance.Plugin.TryGetCapability<IInputPlugin>()!.TriggerResyncAsync(CancellationToken.None);

        rig.Calls.CountOf(InputTargets.Resync).Should().Be(1);
        probe.Lines().Should().Contain("resync");
    }

    [Fact]
    public async Task Calls_of_an_instance_carry_its_owner_and_lifecycle_and_health_calls_carry_none()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("redescribe", "described"));
        var owner = PoolOwners.Instance(instance.InstanceId);
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        var sink = instance.Plugin.TryGetCapability<INotificationSink>()!;

        await input.TriggerResyncAsync(CancellationToken.None);
        await input.SendDeviceCommandAsync(Source, "set-health", "\"Degraded\"", CancellationToken.None);
        await input.SendDeviceCommandAsync(Source, DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true)), CancellationToken.None);
        await input.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);
        await sink.SendNotificationAsync("hello", "world", "info", null, CancellationToken.None);
        await sink.TestNotificationAsync("hello", "world", null, null, CancellationToken.None);
        instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);
        await instance.Plugin.DisposeAsync();

        foreach (var target in new[] { InputTargets.Resync, InputTargets.Command, InputTargets.TypedCommand, InputTargets.Redescribe, SinkTargets.Notify, SinkTargets.TestNotify })
        {
            rig.Calls.OwnersOf(target).Should().Equal([owner], target);
        }

        foreach (var target in new[] { LifecycleTargets.Create, LifecycleTargets.Start, LifecycleTargets.Dispose, LifecycleTargets.Health })
        {
            rig.Calls.OwnersOf(target).Should().NotBeEmpty(target).And.OnlyContain(candidate => candidate == null, target);
        }
    }

    [Fact]
    public async Task Lifecycle_and_health_calls_are_urgent_and_calls_with_an_owner_are_not()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("redescribe", "described"));
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        var sink = instance.Plugin.TryGetCapability<INotificationSink>()!;

        await input.TriggerResyncAsync(CancellationToken.None);
        await input.SendDeviceCommandAsync(Source, "set-health", "\"Degraded\"", CancellationToken.None);
        await input.SendDeviceCommandAsync(Source, DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true)), CancellationToken.None);
        await input.RedescribeDeviceAsync(Source, new RedescribeOptions(), CancellationToken.None);
        await sink.SendNotificationAsync("hello", "world", "info", null, CancellationToken.None);
        await sink.TestNotificationAsync("hello", "world", null, null, CancellationToken.None);
        instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);
        await instance.Plugin.StopAsync(CancellationToken.None);
        await instance.Plugin.DisposeAsync();

        foreach (var target in new[] { LifecycleTargets.Create, LifecycleTargets.Start, LifecycleTargets.Stop, LifecycleTargets.Dispose, LifecycleTargets.Health })
        {
            rig.Calls.UrgencyOf(target).Should().NotBeEmpty(target).And.OnlyContain(urgent => urgent, target);
        }

        foreach (var target in new[] { InputTargets.Resync, InputTargets.Command, InputTargets.TypedCommand, InputTargets.Redescribe, SinkTargets.Notify, SinkTargets.TestNotify })
        {
            rig.Calls.UrgencyOf(target).Should().NotBeEmpty(target).And.OnlyContain(urgent => !urgent, target);
        }
    }

    [Fact]
    public async Task A_start_and_a_dispose_are_answered_while_every_ordinary_slot_is_taken_and_parked()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        var other = rig.NewInstance();
        await other.Plugin.StartAsync(CancellationToken.None);
        await other.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync(Source, "set-health-mode", "\"hang\"", CancellationToken.None);
        using var release = new CancellationTokenSource();
        var fillers = Enumerable.Range(0, PoolCallLimits.MaxOutstanding)
            .Select(_ => rig.Calls.CallAsync(
                LifecycleTargets.Health,
                new InstanceRef(other.InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                new PoolCallOptions(),
                release.Token))
            .ToList();
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Health, PoolCallLimits.MaxOutstanding);

        await instance.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await instance.Plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);

        rig.Calls.CountOf(LifecycleTargets.Start).Should().Be(2);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        await release.CancelAsync();
        foreach (var filler in fillers)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filler);
        }
    }

    [Fact]
    public async Task Disposing_an_older_object_does_not_unbind_a_newer_object_of_the_same_instance()
    {
        await using var rig = await PooledRig.StartAsync();
        var instanceId = Guid.NewGuid();
        var older = rig.NewInstance(instanceId);
        await older.Plugin.StartAsync(CancellationToken.None);
        var replica = rig.Replicas.TryGetLocal(PoolIds.Default)!;
        await replica.Caller.CallAsync(
            LifecycleTargets.Dispose,
            new InstanceRef(instanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            default,
            CancellationToken.None);
        var newer = rig.NewInstance(instanceId);
        await newer.Plugin.StartAsync(CancellationToken.None);

        await older.Plugin.DisposeAsync();

        newer.Binding.Should().NotBeNull();
        await rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            DeviceEventRequest.Create(instanceId, DeviceEventRequest.Removed, Source),
            PoolPluginJson.Default.DeviceEventRequest);
        await newer.Events.Received(1).DeviceRemovedAsync(Source, Arg.Any<CancellationToken>());
        older.Events.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_replica_makes_health_faulted_and_calls_fail_fast()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        var callsBefore = rig.Calls.Targets.Count;

        await rig.LoseReplica();

        var health = instance.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        var command = () => input.SendDeviceCommandAsync(Source, "echo", "{}", CancellationToken.None);
        var failure = await command.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        await instance.Plugin.StopAsync(CancellationToken.None);
        await instance.Plugin.DisposeAsync();
        rig.Calls.Targets.Should().HaveCount(callsBefore);
        instance.Binding.Should().BeNull();
    }

    [Fact]
    public async Task After_an_abandon_a_pooled_plugin_call_fails_without_reaching_the_old_session()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        var callsBefore = rig.Calls.Targets.Count;

        rig.Replicas.Abandon(rig.ReplicaId, "abandoned by the test while its process is still alive");

        var health = instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        var command = () => input.SendDeviceCommandAsync(Source, "echo", "{}", CancellationToken.None);
        var failure = await command.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        await instance.Plugin.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        await instance.Plugin.DisposeAsync();
        rig.Calls.Targets.Should().HaveCount(callsBefore);
    }

    [Fact]
    public async Task A_capability_obtained_while_the_replica_is_not_published_fails_its_call_as_pool_not_running()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var callsBefore = rig.Calls.Targets.Count;
        rig.Replicas.Abandon(rig.ReplicaId, "abandoned by the test while its process is still alive");

        var input = instance.Plugin.TryGetCapability<IInputPlugin>();

        input.Should().NotBeNull();
        var command = () => input!.SendDeviceCommandAsync(Source, "echo", "{}", CancellationToken.None);
        var failure = await command.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Which.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        rig.Calls.Targets.Should().HaveCount(callsBefore);
        await instance.Plugin.DisposeAsync();
    }

    [Theory]
    [InlineData(PooledEnd.FailedStart)]
    [InlineData(PooledEnd.Dispose)]
    [InlineData(PooledEnd.LostPool)]
    public async Task A_failed_start_a_dispose_and_a_lost_pool_each_run_the_cleanups(PooledEnd end)
    {
        var cleanup = new RecordingCleanup();
        await using var rig = await PooledRig.StartAsync(cleanup: cleanup);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CallResult>(new CallResult.Ok("1.0.0")));
        var observed = new ObservedReplicas(rig.Publications);
        var recovery = new PoolLossRecovery(observed, rig.Bindings, manager, Substitute.For<IExternalPoolSessions>(), Substitute.For<IPoolLossOutage>(), NullLogger<PoolLossRecovery>.Instance);
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);
        try
        {
            var instance = end == PooledEnd.FailedStart ? rig.NewInstance(("start", "throw")) : rig.NewInstance();
            if (end == PooledEnd.FailedStart)
            {
                var start = () => instance.Plugin.StartAsync(CancellationToken.None);
                await start.Should().ThrowAsync<PooledPluginCallException>();
            }
            else
            {
                await instance.Plugin.StartAsync(CancellationToken.None);
                cleanup.Calls.Should().BeEmpty();
            }

            if (end == PooledEnd.Dispose)
            {
                await instance.Plugin.DisposeAsync();
            }

            if (end == PooledEnd.LostPool)
            {
                await rig.LoseReplica();
                await cleanup.WhenCalledAsync(1, HangGuard);
                await instance.Plugin.DisposeAsync();
            }

            var unbound = cleanup.Calls.Should().ContainSingle().Subject;
            unbound.SubjectId.Should().Be(instance.InstanceId);
            unbound.ReplicaId.Should().Be(rig.ReplicaId);
            unbound.HostServices.Should().BeSameAs(instance.Host);
        }
        finally
        {
            await recovery.StopAsync(CancellationToken.None);
            recovery.Dispose();
        }
    }

    private sealed class ObservingCleanup(Func<bool> observe) : IPooledBindingCleanup
    {
        private readonly List<bool> observed = [];

        public IReadOnlyList<bool> Observed
        {
            get
            {
                lock (observed)
                {
                    return observed.ToList();
                }
            }
        }

        public void Unbound(PooledBinding binding)
        {
            var seen = observe();
            lock (observed)
            {
                observed.Add(seen);
            }
        }
    }

    public enum PooledEnd
    {
        FailedStart,
        Dispose,
        LostPool,
    }

    [Fact]
    public async Task GetInputPlugin_answers_the_pooled_driver()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var manager = NewManager();
        manager.RegisterTestPlugin(instance.InstanceId, instance.Plugin, PooledRig.FixtureTypeId);

        var input = manager.GetInputPlugin(instance.InstanceId);

        input.Should().NotBeNull();
        await input!.SendDeviceCommandAsync(Source, "echo", "{\"on\":true}", CancellationToken.None);
        await instance.Events.Received(1).DeviceStateChangedAsync(Source, "{\"on\":true}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetOutputPlugins_includes_a_pooled_notification_sink()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var manager = NewManager();
        manager.RegisterTestPlugin(instance.InstanceId, instance.Plugin, PooledRig.FixtureTypeId);

        var outputs = manager.GetOutputPlugins();

        var output = outputs.Should().ContainSingle(pair => pair.InstanceId == instance.InstanceId).Which;
        output.Plugin.Should().BeSameAs(instance.Plugin.TryGetCapability<INotificationSink>());
    }

    private static PluginInstanceManager NewManager()
    {
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new PluginInstanceManager(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(),
                new DiscoveryMatcherIndex([])),
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            scopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            new DomainMetrics(new MeterFactory()),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            timeProvider: TimeProvider.System,
            eligibility: new ReplicaEligibility(),
            generationGuard: PermissivePluginGenerationGuard.Instance,
            runtimeRecords: TestPluginRuntimeRecords.Create(),
            poolHostRule: FixedPoolHostRule.Never(), assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), scopeFactory, HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance), remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup);
    }

    private sealed class MeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);

        public void Dispose()
        {
        }
    }
}

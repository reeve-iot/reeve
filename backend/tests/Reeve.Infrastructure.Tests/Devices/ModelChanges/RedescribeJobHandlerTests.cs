using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class RedescribeJobHandlerTests
{
    private const int ClaimedAttempt = 2;

    [Fact]
    public async Task NotSupported_is_a_terminal_not_supported_failure()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported()));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "not-supported", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Expired_job_still_attempts_local_plugin_before_deadline_completion()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported()));
        var rig = Create(source, plugin);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.DeadlineUtc))!
            .SetValue(rig.Job, DateTimeOffset.UtcNow.AddSeconds(-1));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await plugin.Received(1).RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>());
        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "not-supported", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_described_device_is_not_applied_when_the_plugin_has_no_redescribe_sink()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var rig = Create(source, plugin);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, Substitute.For<IDeviceEventSink>());
        var handler = Rebuild(rig, source, manager, hosts);

        await handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Replacements_listed_on_the_result_reach_the_sink_on_the_device_they_name()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "strip", Guid.NewGuid());
        var strip = new DiscoveredLightDevice(source.ExternalId, "Strip", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var other = new DiscoveredLightDevice("other", "Other", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var onStrip = new SourceChannelReplacement("plug-1", null, "strip", 2);
        var orphan = new SourceChannelReplacement("plug-9", null, "nowhere", 1);
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([strip, other], null, [onStrip, orphan])));
        var rig = Create(source, plugin);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        var received = new List<TypedDiscoveredDevice>();
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(Arg.Do<TypedDiscoveredDevice>(received.Add), Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<DeviceModelGateResult?>(null));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, eventSink);

        await Rebuild(rig, source, manager, hosts).HandleAsync(rig.Job, CancellationToken.None);

        received.Single(device => device.SourceId == "strip").Replacements.Should().Equal(onStrip);
        received.Single(device => device.SourceId == "other").Replacements.Should().BeNull();
    }

    [Fact]
    public async Task A_bare_list_of_replaced_sources_is_passed_on_only_when_one_device_can_take_their_place()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "strip", Guid.NewGuid());
        var strip = new DiscoveredLightDevice(source.ExternalId, "Strip", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var other = new DiscoveredLightDevice("other", "Other", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var seen = new List<IReadOnlyList<string>?>();
        async Task Run(params TypedDiscoveredDevice[] devices)
        {
            var plugin = Substitute.For<IInputPlugin>();
            plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described(devices, ["plug-1"])));
            var rig = Create(source, plugin);
            var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
            ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<Guid?>(),
                    Arg.Any<CancellationToken>(), Arg.Do<IReadOnlyList<string>?>(seen.Add))
                .Returns(Task.FromResult<DeviceModelGateResult?>(null));
            var manager = Substitute.For<IPluginInstanceManager>();
            manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
            var hosts = HostsOf(source, eventSink);
            await Rebuild(rig, source, manager, hosts).HandleAsync(rig.Job, CancellationToken.None);
        }

        await Run(strip);
        seen.Should().ContainSingle().Which.Should().Equal("plug-1");
        seen.Clear();
        await Run(strip, other);
        seen.Should().NotBeEmpty().And.OnlyContain(ids => ids == null);
    }

    [Fact]
    public async Task Duplicate_own_report_uses_the_job_terminal_state_not_the_last_gate_result()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device, device])));
        var rig = Create(source, plugin);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.State))!.SetValue(rig.Job, DeviceModelJobStates.Running);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("light.isOn",
                Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, true, "On")]);
        var call = 0;
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(device, rig.Job.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var first = Interlocked.Increment(ref call) == 1;
                if (first) typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.State))!
                    .SetValue(rig.Job, DeviceModelJobStates.Applied);
                return Task.FromResult<DeviceModelGateResult?>(new DeviceModelGateResult(
                    ModelChangePathKind.Structural, first ? Guid.NewGuid() : null,
                    descriptor, new HashSet<string>(StringComparer.Ordinal)));
            });
        rig.Store.ReadWithRevalidationAsync(rig.Job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelJobRead?>(new DeviceModelJobRead(rig.Job, null)));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, eventSink);
        var handler = Rebuild(rig, source, manager, hosts);

        await handler.HandleAsync(rig.Job, CancellationToken.None);

        call.Should().Be(2);
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Plugin_timeout_is_a_terminal_timeout_failure()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<RedescribeResult>(new TaskCompletionSource<RedescribeResult>().Task));
        var rig = Create(source, plugin, callTimeout: TimeSpan.FromMilliseconds(20));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "timeout", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unreachable_plugin_result_is_terminal()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Unreachable("offline")));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "unreachable", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalid_options_are_not_reported_as_unknown_result()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var rig = Create(source, Substitute.For<IInputPlugin>());
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Options))!.SetValue(rig.Job, "{");

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "invalid-options", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Null_plugin_result_is_an_unknown_result_failure()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(null!));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "unknown-result", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Plugin_exception_has_a_distinct_failure_reason()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<RedescribeResult>>(_ => throw new InvalidOperationException("apply failed"));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "plugin-error", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Described_siblings_are_discovered_when_the_job_source_is_missing()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var sibling = new DiscoveredLightDevice("sensor-2", "Lamp two", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([sibling])));
        var rig = Create(source, plugin);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, eventSink);
        var handler = Rebuild(rig, source, manager, hosts);

        await handler.HandleAsync(rig.Job, CancellationToken.None);

        await ((IRedescribeDeviceEventSink)eventSink).Received(1).DeviceRedescribedAsync(sibling, null, Arg.Any<CancellationToken>());
        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "invalid-descriptor", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Throwing_sibling_does_not_abort_remaining_discovery_results()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var bad = new DiscoveredLightDevice("bad", "Bad", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var good = new DiscoveredLightDevice("good", "Good", null, new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([bad, good])));
        var rig = Create(source, plugin);
        var sink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        ((IRedescribeDeviceEventSink)sink).DeviceRedescribedAsync(bad, null, Arg.Any<CancellationToken>())
            .Returns<Task<DeviceModelGateResult?>>(_ => throw new InvalidOperationException("bad sibling"));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, sink);

        await Rebuild(rig, source, manager, hosts).HandleAsync(rig.Job, CancellationToken.None);

        await ((IRedescribeDeviceEventSink)sink).Received(1).DeviceRedescribedAsync(good, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Own_registration_failure_has_a_distinct_reason()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var rig = Create(source, plugin);
        var sink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        ((IRedescribeDeviceEventSink)sink).DeviceRedescribedAsync(device, rig.Job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelGateResult?>(null));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, sink);

        await Rebuild(rig, source, manager, hosts).HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "registration-failed", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Own_apply_exception_has_a_distinct_reason()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var rig = Create(source, plugin);
        var sink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        ((IRedescribeDeviceEventSink)sink).DeviceRedescribedAsync(device, rig.Job.Id, Arg.Any<CancellationToken>())
            .Returns<Task<DeviceModelGateResult?>>(_ => throw new InvalidOperationException("apply failed"));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var hosts = HostsOf(source, sink);

        await Rebuild(rig, source, manager, hosts).HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "apply-failed", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Described_result_uses_normal_discovery_and_redescribe_ingest_paths()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var sourceId = Guid.NewGuid();
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        var hosts = HostsOf(source, eventSink);
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("light.isOn",
                Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, true, "On")]);
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(device, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelGateResult?>(new DeviceModelGateResult(ModelChangePathKind.Structural, Guid.NewGuid(), descriptor,
                new HashSet<string>(StringComparer.Ordinal))));
        var store = Substitute.For<IDeviceModelJobStore>();
        var handler = new RedescribeJobHandler(resolver, plugins, store, hosts,
            Options.Create(new DeviceModelOptions()), NullLogger<RedescribeJobHandler>.Instance);
        var job = NewJob(sourceId);

        await handler.HandleAsync(job, CancellationToken.None);

        await ((IRedescribeDeviceEventSink)eventSink).Received().DeviceRedescribedAsync(device, job.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_that_does_not_own_the_device_is_a_terminal_unreachable_failure()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "unreachable", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stopped_instance_fails_as_plugin_not_running()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var rig = Create(source, null);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_instance_disabled_while_its_plugin_answered_fails_as_plugin_not_running()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var hosts = Substitute.For<IPooledInstanceHosts>();
        hosts.GetAsync(source.PluginInstanceId, null, Arg.Any<CancellationToken>())
            .Returns<ValueTask<PooledInstanceHost>>(_ => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "disabled"));
        var rig = Create(source, plugin, hosts: hosts);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, ClaimedAttempt, DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PluginCallCodes.PoolNotRunning)]
    [InlineData(PoolCallCodes.SessionEnded)]
    public async Task A_job_whose_pool_is_not_connected_is_tried_again(string code)
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<RedescribeResult>>(_ => throw new PooledPluginCallException(code, "no pool"));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received(1).SetRedescribeRetryReasonAsync(rig.Job.Id, ClaimedAttempt, "plugin-not-running", Arg.Any<CancellationToken>());
        await rig.Store.Received(1).ScheduleRetryAsync(rig.Job.Id, ClaimedAttempt, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    private static Rig Create(DeviceModelRedescribeSource source, IInputPlugin? plugin,
        IPooledInstanceHosts? hosts = null, TimeSpan? callTimeout = null)
    {
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var store = Substitute.For<IDeviceModelJobStore>();
        var handler = new RedescribeJobHandler(resolver, plugins, store, hosts ?? Substitute.For<IPooledInstanceHosts>(),
            Options.Create(new DeviceModelOptions { RedescribeCallTimeout = callTimeout ?? TimeSpan.FromSeconds(5) }),
            NullLogger<RedescribeJobHandler>.Instance);
        return new(handler, NewJob(Guid.NewGuid()), store);
    }

    private static RedescribeJobHandler Rebuild(Rig rig, DeviceModelRedescribeSource source,
        IPluginInstanceManager manager, IPooledInstanceHosts hosts)
    {
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        return new RedescribeJobHandler(resolver, manager, rig.Store, hosts,
            Options.Create(new DeviceModelOptions { RedescribeCallTimeout = TimeSpan.FromSeconds(5) }),
            NullLogger<RedescribeJobHandler>.Instance);
    }

    private static IPooledInstanceHosts HostsOf(DeviceModelRedescribeSource source, IDeviceEventSink sink)
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", source.PluginInstanceId, PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        var hosts = Substitute.For<IPooledInstanceHosts>();
        hosts.GetAsync(source.PluginInstanceId, null, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new PooledInstanceHost(binding, sink)));
        return hosts;
    }

    private static DeviceModelJob NewJob(Guid sourceId)
    {
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, sourceId, Guid.NewGuid(),
            "{}", Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, ClaimedAttempt);
        return job;
    }

    private sealed record Rig(RedescribeJobHandler Handler, DeviceModelJob Job, IDeviceModelJobStore Store);
}

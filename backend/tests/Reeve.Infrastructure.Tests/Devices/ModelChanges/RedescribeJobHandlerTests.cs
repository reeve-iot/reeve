using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using static Reeve.Infrastructure.Tests.Cluster.ReplicaRunningTests;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class RedescribeJobHandlerTests
{
    [Fact]
    public async Task NotSupported_is_a_terminal_not_supported_failure()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported()));
        var rig = Create(source, plugin);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "not-supported", null, Arg.Any<CancellationToken>());
        await rig.Relay.DidNotReceive().ListLivePeersAsync();
        await rig.Relay.DidNotReceive().SendToReplicaAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotOwner_with_no_running_peer_fails_unreachable()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var rig = Create(source, plugin, relay);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "unreachable", null, Arg.Any<CancellationToken>());
        await relay.DidNotReceive().SendToReplicaAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotOwner_relays_to_live_peers_and_accepts_the_first_answer()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var peer = "peer";
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([peer]));
        relay.SendToReplicaAsync(peer, "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("unchanged")));
        var rig = Create(source, plugin, relay);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await relay.Received(1).SendToReplicaAsync(peer, "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task No_live_owner_schedules_a_retry_until_the_deadline()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>(["peer"]));
        relay.SendToReplicaAsync("peer", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("not-owner")));
        var rig = Create(source, plugin, relay);
        SetClaim(rig.Job);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await relay.Received(1).ListLivePeersAsync();
        await rig.Store.Received().ScheduleRetryAsync(rig.Job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("list")]
    [InlineData("send")]
    public async Task Relay_unavailable_records_retry_reason_for_deadline_sweep(string failurePoint)
    {
        var rig = NotOwnerRig();
        SetClaim(rig.Job);
        if (failurePoint == "list")
            rig.Relay.ListLivePeersAsync().Returns<Task<IReadOnlyList<string>>>(_ => throw new InvalidOperationException("Redis unavailable"));
        else
        {
            var peer = "peer";
            rig.Relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([peer]));
            rig.Relay.SendToReplicaAsync(peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns<Task<ReplicaRelayOutcome>>(_ => throw new InvalidOperationException("Redis unavailable"));
        }

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received(1).SetRedescribeRetryReasonAsync(rig.Job.Id, "worker", "relay-unavailable", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Expired_no_owner_job_records_no_owner_for_the_database_sweep()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>(["peer"]));
        relay.SendToReplicaAsync("peer", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("not-owner")));
        var rig = Create(source, plugin, relay);
        SetClaim(rig.Job);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.DeadlineUtc))!
            .SetValue(rig.Job, DateTimeOffset.UtcNow.AddSeconds(-1));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().SetRedescribeRetryReasonAsync(rig.Job.Id, Arg.Any<string>(), "no-owner", Arg.Any<CancellationToken>());
        await rig.Store.Received().ScheduleRetryAsync(rig.Job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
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
        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "not-supported", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_plugin_on_claimant_walks_to_running_peers()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>(["peer"]));
        relay.SendToReplicaAsync("peer", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("applied")));
        var rig = Create(source, null, relay);
        SetClaim(rig.Job);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await relay.Received(1).SendToReplicaAsync("peer", "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), DeviceModelJobStates.Failed,
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Peer_without_plugin_answers_not_owner_without_completing_job()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var rig = Create(source, null);

        var reply = await rig.Handler.HandlePeerAsync(rig.Job, CancellationToken.None);

        reply.Should().Be("not-owner");
        await rig.Store.DidNotReceive().TryCompleteRedescribeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Peer_returns_terminal_plugin_failure_for_the_claimant_to_complete()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported()));
        var rig = Create(source, plugin);

        var reply = await rig.Handler.HandlePeerAsync(rig.Job, CancellationToken.None);

        reply.Should().Be("failed:not-supported");
        await rig.Store.DidNotReceive().TryCompleteRedescribeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Peer_does_not_run_a_terminal_job_again()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        var rig = Create(source, plugin);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.State))!.SetValue(rig.Job, DeviceModelJobStates.Failed);

        var reply = await rig.Handler.HandlePeerAsync(rig.Job, CancellationToken.None);

        reply.Should().Be(DeviceModelJobStates.Failed);
        await plugin.DidNotReceive().RedescribeDeviceAsync(Arg.Any<string>(), Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>());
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(Substitute.For<IDeviceEventSink>());
        var handler = Rebuild(rig, source, manager);

        await handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Peer_returns_applied_after_its_discovery_sink_commits_the_job()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var rig = Create(source, plugin);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("light.isOn",
                Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, true, "On")]);
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(device, rig.Job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelGateResult?>(new DeviceModelGateResult(ModelChangePathKind.Structural,
                Guid.NewGuid(), descriptor, new HashSet<string>(StringComparer.Ordinal))));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
        var handler = Rebuild(rig, source, manager);

        var reply = await handler.HandlePeerAsync(rig.Job, CancellationToken.None);

        reply.Should().Be(DeviceModelJobStates.Applied);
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);

        await Rebuild(rig, source, manager).HandlePeerAsync(rig.Job, CancellationToken.None);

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
            manager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
            await Rebuild(rig, source, manager).HandlePeerAsync(rig.Job, CancellationToken.None);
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
        var handler = Rebuild(rig, source, manager);

        var reply = await handler.HandlePeerAsync(rig.Job, CancellationToken.None);

        reply.Should().Be(DeviceModelJobStates.Applied);
        call.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gone_or_not_taken_peer_is_skipped(bool targetGone)
    {
        var rig = NotOwnerRig();
        SetClaim(rig.Job);
        var first = "first";
        var second = "second";
        rig.Relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([first, second]));
        rig.Relay.SendToReplicaAsync(first, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(targetGone ? new ReplicaRelayOutcome.TargetGone() : new ReplicaRelayOutcome.NotTaken()));
        rig.Relay.SendToReplicaAsync(second, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("unchanged")));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Relay.Received(1).SendToReplicaAsync(first, "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await rig.Relay.Received(1).SendToReplicaAsync(second, "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotOwner_answer_moves_to_next_peer()
    {
        var rig = NotOwnerRig();
        SetClaim(rig.Job);
        var first = "first";
        var second = "second";
        rig.Relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([first, second]));
        rig.Relay.SendToReplicaAsync(first, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("not-owner")));
        rig.Relay.SendToReplicaAsync(second, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("applied")));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Relay.Received(1).SendToReplicaAsync(second, "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_peer_reply_completes_with_its_reason_and_ends_the_walk()
    {
        var rig = NotOwnerRig();
        SetClaim(rig.Job);
        var peer = "peer";
        var after = "after";
        rig.Relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([peer, after]));
        rig.Relay.SendToReplicaAsync(peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("failed:not-supported")));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "not-supported", null, Arg.Any<CancellationToken>());
        await rig.Relay.DidNotReceive().SendToReplicaAsync(after, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_answer_or_relay_failure_stops_peer_walk_for_lease_recovery(bool failed)
    {
        var rig = NotOwnerRig();
        SetClaim(rig.Job);
        var first = "first";
        var second = "second";
        rig.Relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([first, second]));
        rig.Relay.SendToReplicaAsync(first, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(failed ? new ReplicaRelayOutcome.Failed() : new ReplicaRelayOutcome.NoAnswer()));

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Relay.DidNotReceive().SendToReplicaAsync(second, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        if (failed)
            await rig.Store.Received(1).SetRedescribeRetryReasonAsync(rig.Job.Id, "worker", "relay-unavailable", Arg.Any<CancellationToken>());
        await rig.Store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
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

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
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

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "unreachable", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalid_options_are_not_reported_as_unknown_result()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var rig = Create(source, Substitute.For<IInputPlugin>());
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Options))!.SetValue(rig.Job, "{");

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "invalid-options", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_plugin_with_no_running_peer_is_terminal_plugin_not_running()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var rig = Create(source, null, relay);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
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

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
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

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
        var handler = Rebuild(rig, source, manager);

        await handler.HandleAsync(rig.Job, CancellationToken.None);

        await ((IRedescribeDeviceEventSink)eventSink).Received(1).DeviceRedescribedAsync(sibling, null, Arg.Any<CancellationToken>());
        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(sink);

        await Rebuild(rig, source, manager).HandleAsync(rig.Job, CancellationToken.None);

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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(sink);

        await Rebuild(rig, source, manager).HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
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
        manager.GetDeviceEventSink(source.PluginInstanceId).Returns(sink);

        await Rebuild(rig, source, manager).HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "apply-failed", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Peer_apply_after_claimant_times_out_keeps_the_single_applied_terminal_result()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var job = NewJob(Guid.NewGuid());
        SetClaim(job);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.State))!.SetValue(job, DeviceModelJobStates.Running);
        var peerCallEnteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPeerCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptorApplied = false;
        var terminalTransitions = 0;
        var modelEventIds = new List<Guid>();
        var plugin = Substitute.For<IInputPlugin>();
        var device = new DiscoveredLightDevice(source.ExternalId, "Lamp", null,
            new DiscoveredToggleFeature("light.isOn", "On", true));
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([device])));
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("light.isOn",
                Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, true, "On")]);
        var eventSink = Substitute.For<IDeviceEventSink, IRedescribeDeviceEventSink>();
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(device, job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => ApplyAtPeerAsync());

        async Task<DeviceModelGateResult?> ApplyAtPeerAsync()
        {
            peerCallEnteredGate.TrySetResult();
            await allowPeerCommit.Task;
            descriptorApplied = true;
            Interlocked.Increment(ref terminalTransitions);
            var eventId = Guid.NewGuid();
            lock (modelEventIds) modelEventIds.Add(eventId);
            typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.State))!.SetValue(job, DeviceModelJobStates.Applied);
            typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.ModelEventId))!.SetValue(job, eventId);
            return new DeviceModelGateResult(ModelChangePathKind.Structural, eventId, descriptor,
                new HashSet<string>(StringComparer.Ordinal));
        }
        var peerManager = Substitute.For<IPluginInstanceManager>();
        peerManager.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        peerManager.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        var store = Substitute.For<IDeviceModelJobStore>();
        store.ReadWithRevalidationAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<DeviceModelJobRead?>(new DeviceModelJobRead(job, null)));
        var peerHandler = new RedescribeJobHandler(resolver, peerManager, store, Substitute.For<IReplicaRequestRelay>(),
            Options.Create(new DeviceModelOptions()), NullLogger<RedescribeJobHandler>.Instance);

        var claimantPlugin = Substitute.For<IInputPlugin>();
        claimantPlugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var peer = "owner";
        var relay = Substitute.For<IReplicaRequestRelay>();
        var timedOut = new TaskCompletionSource<ReplicaRelayOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>([peer]));
        relay.SendToReplicaAsync(peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(timedOut.Task);
        var claimantManager = Substitute.For<IPluginInstanceManager>();
        claimantManager.GetInputPlugin(source.PluginInstanceId).Returns(claimantPlugin);
        var claimantHandler = new RedescribeJobHandler(resolver, claimantManager, store, relay,
            Options.Create(new DeviceModelOptions()), NullLogger<RedescribeJobHandler>.Instance);

        var peerTask = peerHandler.HandlePeerAsync(job, CancellationToken.None);
        await peerCallEnteredGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        timedOut.TrySetResult(new ReplicaRelayOutcome.NoAnswer());
        await claimantHandler.HandleAsync(job, CancellationToken.None);
        allowPeerCommit.TrySetResult();
        var peerReply = await peerTask.WaitAsync(TimeSpan.FromSeconds(2));

        peerReply.Should().Be(DeviceModelJobStates.Applied);
        descriptorApplied.Should().BeTrue();
        terminalTransitions.Should().Be(1);
        modelEventIds.Should().ContainSingle();
        job.ModelEventId.Should().Be(modelEventIds.Single());
        await store.DidNotReceive().TryCompleteRedescribeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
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
        plugins.GetDeviceEventSink(source.PluginInstanceId).Returns(eventSink);
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability("light.isOn",
                Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, true, "On")]);
        ((IRedescribeDeviceEventSink)eventSink).DeviceRedescribedAsync(device, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelGateResult?>(new DeviceModelGateResult(ModelChangePathKind.Structural, Guid.NewGuid(), descriptor,
                new HashSet<string>(StringComparer.Ordinal))));
        var store = Substitute.For<IDeviceModelJobStore>();
        var handler = new RedescribeJobHandler(resolver, plugins, store, Substitute.For<IReplicaRequestRelay>(),
            Options.Create(new DeviceModelOptions()), NullLogger<RedescribeJobHandler>.Instance);
        var job = NewJob(sourceId);

        await handler.HandleAsync(job, CancellationToken.None);

        await ((IRedescribeDeviceEventSink)eventSink).Received().DeviceRedescribedAsync(device, job.Id, Arg.Any<CancellationToken>());
    }

    private static (ClusterAskReplicaRequestRelay Relay, IClusterAsk Ask, IDisposable Dispatcher) SingleNodeRelay()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("only");
        var identity = new ReplicaProcessIdentity(replica);
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());
        var dispatcher = new ReeveMemberAskDispatcher(
            identity, envelope, Options.Create(new HostOptions()), NullLogger<ReeveMemberAskDispatcher>.Instance);
        var status = Substitute.For<IClusterStatus>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Roster(Member("only", "active", true)));
        var ask = Substitute.For<IClusterAsk>();
        var relay = new ClusterAskReplicaRequestRelay(
            identity, dispatcher, envelope, new Lazy<IClusterAsk>(() => ask), status, new FakeTimeProvider(),
            NullLogger<ClusterAskReplicaRequestRelay>.Instance);
        return (relay, ask, dispatcher);
    }

    [Fact]
    public async Task On_a_single_node_a_local_NotOwner_fails_unreachable_at_once_and_asks_no_one()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var (relay, ask, dispatcher) = SingleNodeRelay();
        using var _ = dispatcher;
        var rig = Create(source, plugin, relay);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "unreachable", null, Arg.Any<CancellationToken>());
        ask.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task On_a_single_node_a_missing_plugin_fails_plugin_not_running_at_once_and_asks_no_one()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var (relay, ask, dispatcher) = SingleNodeRelay();
        using var _ = dispatcher;
        var rig = Create(source, null, relay);

        await rig.Handler.HandleAsync(rig.Job, CancellationToken.None);

        await rig.Store.Received().TryCompleteAsync(rig.Job.Id, Arg.Any<string>(), DeviceModelJobStates.Failed,
            "plugin-not-running", null, Arg.Any<CancellationToken>());
        ask.ReceivedCalls().Should().BeEmpty();
    }

    private static Rig Create(DeviceModelRedescribeSource source, IInputPlugin? plugin,
        IReplicaRequestRelay? relay = null, TimeSpan? callTimeout = null)
    {
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetInputPlugin(source.PluginInstanceId).Returns(plugin);
        var gate = Substitute.For<IDeviceModelGate>();
        var store = Substitute.For<IDeviceModelJobStore>();
        var relayDouble = relay ?? Substitute.For<IReplicaRequestRelay>();
        var handler = new RedescribeJobHandler(resolver, plugins, store, relayDouble,
            Options.Create(new DeviceModelOptions { RedescribeCallTimeout = callTimeout ?? TimeSpan.FromSeconds(5) }),
            NullLogger<RedescribeJobHandler>.Instance);
        var job = NewJob(Guid.NewGuid());
        return new(handler, job, store, relayDouble);
    }

    private static RedescribeJobHandler Rebuild(Rig rig, DeviceModelRedescribeSource source,
        IPluginInstanceManager manager)
    {
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        return new RedescribeJobHandler(resolver, manager, rig.Store, rig.Relay,
            Options.Create(new DeviceModelOptions { RedescribeCallTimeout = TimeSpan.FromSeconds(5) }),
            NullLogger<RedescribeJobHandler>.Instance);
    }

    private static Rig NotOwnerRig()
    {
        var source = new DeviceModelRedescribeSource(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
        var plugin = Substitute.For<IInputPlugin>();
        plugin.RedescribeDeviceAsync(source.ExternalId, Arg.Any<RedescribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotOwner()));
        var relay = Substitute.For<IReplicaRequestRelay>();
        return Create(source, plugin, relay);
    }

    private static DeviceModelJob NewJob(Guid sourceId)
        => new(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, sourceId, Guid.NewGuid(),
            "{}", Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));

    private static void SetClaim(DeviceModelJob job)
        => typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.ClaimedBy))!.SetValue(job, "worker");

    private sealed record Rig(RedescribeJobHandler Handler, DeviceModelJob Job, IDeviceModelJobStore Store,
        IReplicaRequestRelay Relay);
}

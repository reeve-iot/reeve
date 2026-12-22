using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class MatterBridgeLiveStateForwarderTests
{
    private static readonly AsyncLocal<bool> CountWaitExceptions = new();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Drain_waits_reuse_the_signal_waiter_across_holder_refresh_deadlines()
    {
        var fixture = new Fixture(MatterBridgeLinkHolder.Undetermined, withExposedLight: true);
        fixture.Relay.BeforePublish = () => fixture.FakeTime.AdjustTime(fixture.Time.GetUtcNow().AddMilliseconds(0.6));
        var firstChanceWaitExceptions = 0;
        void ObserveFirstChance(object? _, FirstChanceExceptionEventArgs args)
        {
            if (CountWaitExceptions.Value && args.Exception is OperationCanceledException)
                Interlocked.Increment(ref firstChanceWaitExceptions);
        }

        AppDomain.CurrentDomain.FirstChanceException += ObserveFirstChance;
        CountWaitExceptions.Value = true;
        try
        {
            await using var forwarder = fixture.Create();
            await forwarder.StartAsync(CancellationToken.None);
            await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

            var timerBefore = fixture.TimerCreations;
            var delayBefore = forwarder.DelayWaitCreations;
            await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
            await fixture.Relay.OnePublish.Task.WaitAsync(Patience);
            await fixture.WaitUntilParkedAsync(forwarder);
            forwarder.DelayWaitCreations.Should().BeGreaterThan(delayBefore);
            fixture.TimerCreations.Should().BeGreaterThan(timerBefore);
            var beforeResidualWait = forwarder.DelayWaitCreations;
            fixture.AtNextTimerFiring(() => fixture.FakeTime.AdjustTime(DateTimeOffset.UnixEpoch.AddMilliseconds(1999.6)));
            fixture.FakeTime.Advance(TimeSpan.FromSeconds(2));
            await fixture.WaitUntilParkedAsync(forwarder);
            forwarder.DelayWaitCreations.Should().BeGreaterThan(beforeResidualWait);
            var parkedResidualWaitCount = forwarder.DelayWaitCreations;
            await Fixture.SettleAsync(forwarder);
            forwarder.DelayWaitCreations.Should().Be(parkedResidualWaitCount + 1, "only the requested pass arms a wait");
            var signalWaitsBeforeDeadlines = forwarder.SignalWaitCreations;
            await fixture.AdvanceUntilHolderAsksAsync(forwarder, 2, advanceBy: TimeSpan.FromMilliseconds(1));
            for (var read = 3; read <= 4; read++)
            {
                var before = forwarder.DelayWaitCreations;
                await fixture.AdvanceUntilHolderAsksAsync(
                    forwarder,
                    read,
                    firstAdvance: TimeSpan.FromMilliseconds(1999),
                    advanceBy: TimeSpan.FromMilliseconds(1));
                (forwarder.DelayWaitCreations - before).Should().BeLessThan(5);
            }

            firstChanceWaitExceptions.Should().Be(0);
            forwarder.SignalWaitCreations.Should().Be(signalWaitsBeforeDeadlines, "a deadline wake-up keeps the parked signal waiter");
            (forwarder.DelayWaitCreations - delayBefore).Should().BeLessThan(8);
            (fixture.TimerCreations - timerBefore).Should().BeLessThan(8);
            fixture.Relay.Published.Should().ContainSingle();
        }
        finally
        {
            CountWaitExceptions.Value = false;
            AppDomain.CurrentDomain.FirstChanceException -= ObserveFirstChance;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_remote_link_holder_means_no_device_or_metadata_reads(bool heldHere)
    {
        var fixture = new Fixture(heldHere ? null : MatterBridgeLinkHolder.None);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await Fixture.SettleAsync(forwarder);

        await fixture.Read.DidNotReceiveWithAnyArgs().GetVisibleDevicesForUserAsync(default, default);
        fixture.MatterReadCount.Should().Be(0);
    }

    [Fact]
    public async Task The_host_services_of_an_exposure_refresh_say_the_bridge_id_is_no_plugin_instance()
    {
        var fixture = new Fixture(Remote);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        var context = fixture.HostServicesContexts.Should().NotBeEmpty().And.Subject.First();
        context.InstanceId.Should().Be(MatterBridgeWellKnownIds.MatterBridge);
        context.PluginTypeId.Should().Be(MatterBridgeWellKnownIds.AdapterType);
        context.PluginInstanceId.Should().BeNull("the bridge id is a workload id, no row of plugin_instances");
    }

    [Fact]
    public async Task Remote_holder_refreshes_on_start_state_signal_and_safety_interval_only()
    {
        var fixture = new Fixture(Remote);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        fixture.StateSignal.Raise();
        await fixture.WaitForExposureRefreshesAsync(forwarder, 2);
        await Fixture.SettleAsync(forwarder);
        fixture.FakeTime.Advance(TimeSpan.FromSeconds(44));
        await Fixture.SettleAsync(forwarder);
        fixture.VisibleReadCount.Should().Be(2);
        fixture.FakeTime.Advance(TimeSpan.FromSeconds(1));
        await fixture.WaitForExposureRefreshesAsync(forwarder, 3);
        fixture.VisibleReadCount.Should().Be(3);
    }

    [Fact]
    public async Task Handler_stays_non_blocking_and_coalesces_reports_while_publish_is_blocked()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        fixture.Relay.BlockFirstPublish = true;
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        fixture.StateSignal.Raise();
        var id = fixture.LightId;
        var sourceId = Guid.NewGuid();

        await fixture.Feed.PublishAsync(Snapshot(id, 0), Values(0), new(sourceId, 1), CancellationToken.None).WaitAsync(Patience);
        await fixture.Relay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.Feed.PublishAsync(Snapshot(id, 1), Values(1), new(sourceId, 2), CancellationToken.None).WaitAsync(Patience);
        await fixture.Feed.PublishAsync(Snapshot(id, 2), Values(2), new(sourceId, 3), CancellationToken.None).WaitAsync(Patience);
        await fixture.Feed.PublishAsync(Snapshot(id, 3), Values(-1), new(sourceId, 2), CancellationToken.None).WaitAsync(Patience);
        fixture.Relay.ReleaseFirstPublish.TrySetResult();

        await fixture.Relay.TwoPublishes.Task.WaitAsync(Patience);
        fixture.Relay.Published.Should().HaveCount(2);
        fixture.Relay.Published[1].CanonicalState["brightness"]!.Number.Should().Be(2);
    }

    [Fact]
    public async Task Stopping_while_a_publish_is_in_flight_completes_without_reporting_a_publish_failure()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        fixture.Relay.BlockFirstPublish = true;
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(0), new(Guid.NewGuid(), 1), CancellationToken.None).WaitAsync(Patience);
        await fixture.Relay.FirstPublishStarted.Task.WaitAsync(Patience);

        await forwarder.StopAsync(CancellationToken.None).WaitAsync(Patience);

        fixture.Logger.PublishFailures.Should().Be(0, "a cancelled publish is a stop, not a failure");
    }

    [Fact]
    public async Task Ineligible_reports_are_skipped_and_stopped_forwarder_unsubscribes()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        fixture.StateSignal.Raise();
        var id = fixture.LightId;
        var invalidType = Snapshot(id, 0) with { DeviceType = "NotADeviceType" };
        await Fixture.SettleAsync(forwarder);
        await fixture.Feed.PublishAsync(invalidType, Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        fixture.Relay.Published.Should().BeEmpty();

        await forwarder.StopAsync(CancellationToken.None);
        await fixture.Feed.PublishAsync(Snapshot(id, 1), Values(2), new(id, 1), CancellationToken.None);
        fixture.Relay.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Remote_holder_does_not_publish_an_unexposed_device_or_after_unexpose_hint()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        fixture.ExposureEnabled = false;
        fixture.StateSignal.Raise();
        await fixture.WaitForExposureRefreshesAsync(forwarder, 2);
        await Fixture.SettleAsync(forwarder);
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        fixture.Relay.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wall_clock_stepped_back_months_does_not_stop_the_loop_asking_the_holder()
    {
        var fixture = new Fixture(MatterBridgeLinkHolder.Undetermined);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForHolderAsksAtLeastAsync(1);

        fixture.StepWallClock(-TimeSpan.FromDays(190));
        var asks = fixture.HolderAsks;
        await fixture.AdvanceUntilHolderAsksAsync(forwarder, asks + 2);
    }

    [Fact]
    public async Task An_unanswered_holder_question_keeps_the_last_answered_remote_holder()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        fixture.StateSignal.Raise();
        fixture.Answer = MatterBridgeLinkHolder.Undetermined;
        await fixture.AdvanceUntilHolderAsksAsync(forwarder, 2);
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await fixture.Relay.OnePublish.Task.WaitAsync(Patience);
        fixture.Relay.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unanswered_holder_question_from_the_start_still_forwards_because_a_holder_may_exist()
    {
        var fixture = new Fixture(MatterBridgeLinkHolder.Undetermined, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await fixture.Relay.OnePublish.Task.WaitAsync(Patience);
        fixture.Relay.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task The_holder_is_asked_once_per_exposure_refresh_and_not_on_every_pass()
    {
        var fixture = new Fixture(Remote);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        await Fixture.SettleAsync(forwarder);

        fixture.FakeTime.Advance(TimeSpan.FromSeconds(44));
        await Fixture.SettleAsync(forwarder);
        fixture.HolderAsks.Should().Be(1, "an answer holds for the 45 s exposure refresh");
        await fixture.AdvanceUntilHolderAsksAsync(forwarder, 2, firstAdvance: TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_replica_that_gains_the_link_stops_forwarding_and_one_that_loses_it_asks_again()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        await Fixture.SettleAsync(forwarder);

        fixture.HeldHere = true;
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        fixture.Relay.Published.Should().BeEmpty("this replica holds the link, so there is nobody to publish to");
        await fixture.AdvancePassesAsync(forwarder, 3);

        fixture.HeldHere = false;
        fixture.Answer = MatterBridgeLinkHolder.None;
        var asks = fixture.HolderAsks;
        await fixture.AdvancePassesAsync(forwarder, 2);
        fixture.HolderAsks.Should().BeGreaterThan(asks, "a replica that let the link go asks who holds it, without waiting out the refresh");
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 1), Values(2), new(fixture.LightId, 2), CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        fixture.Relay.Published.Should().BeEmpty("no replica holds the link");
    }

    [Fact]
    public async Task A_state_signal_refreshes_the_exposed_set_from_the_current_state()
    {
        var fixture = new Fixture(Remote, withExposedLight: true) { ExposureEnabled = false };
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);
        await Fixture.SettleAsync(forwarder);
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        fixture.Relay.Published.Should().BeEmpty();

        fixture.ExposureEnabled = true;
        fixture.StateSignal.Raise();
        await fixture.WaitForExposureRefreshesAsync(forwarder, 2);
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 1), Values(2), new(fixture.LightId, 2), CancellationToken.None);

        await fixture.Relay.OnePublish.Task.WaitAsync(Patience);
        fixture.Relay.Published.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_of_the_matter_or_device_state_refreshes_the_exposed_set(bool matterChanged)
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        if (matterChanged) fixture.Matter.RaiseChanged();
        else fixture.DeviceStates.RaiseChanged();

        await fixture.WaitForExposureRefreshesAsync(forwarder, 2);
    }

    [Fact]
    public async Task Without_a_loaded_state_the_cached_exposed_set_stays_and_the_refresh_is_retried()
    {
        var fixture = new Fixture(Remote, withExposedLight: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        fixture.Serving = false;
        fixture.StateSignal.Raise();
        await Spin.UntilAsync(() => fixture.MatterReadCount >= 2, Patience);
        fixture.MatterReadCount.Should().BeGreaterThanOrEqualTo(2);
        fixture.VisibleReadCount.Should().Be(1, "nothing is read without a loaded state");
        await fixture.Feed.PublishAsync(Snapshot(fixture.LightId, 0), Values(1), new(fixture.LightId, 1), CancellationToken.None);
        await fixture.Relay.OnePublish.Task.WaitAsync(Patience);
        fixture.Relay.Published.Should().ContainSingle();

        fixture.Serving = true;
        await Fixture.SettleAsync(forwarder);
        fixture.FakeTime.Advance(TimeSpan.FromSeconds(2));
        await Spin.UntilAsync(() => fixture.MatterReadCount >= 3, Patience);
        fixture.MatterReadCount.Should().BeGreaterThanOrEqualTo(3, "the refresh is retried once the state is loaded");
    }

    [Fact]
    public async Task Failed_exposure_refresh_retries_after_the_bounded_fake_time_interval()
    {
        var fixture = new Fixture(Remote, withExposedLight: true)
        {
            MatterFailuresRemaining = 1,
        };
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.Logger.ExposureRefreshFailed.Task.WaitAsync(Patience);
        await Fixture.SettleAsync(forwarder);
        fixture.MatterFailuresRemaining = 0;
        fixture.FakeTime.Advance(TimeSpan.FromSeconds(2));
        await Spin.UntilAsync(() => fixture.MatterReadCount >= 2 && fixture.VisibleReadCount >= 1, Patience);
        await Fixture.SettleAsync(forwarder);
        fixture.MatterReadCount.Should().Be(2);
        fixture.VisibleReadCount.Should().Be(1);
    }

    private static DeviceEventSnapshot Press(Guid deviceId, int button, DateTimeOffset? observedAt = null, string? raw = null) => new(
        deviceId, DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: button),
        DateTimeOffset.UnixEpoch, raw, observedAt);

    private static async Task<Fixture.Started> StartedForwardingAsync(Fixture fixture)
    {
        var started = new Fixture.Started(fixture.Create());
        try
        {
            await started.Forwarder.StartAsync(CancellationToken.None);
            await fixture.WaitForExposureRefreshesAsync(started.Forwarder, 1);
            return started;
        }
        catch
        {
            await started.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task A_press_on_an_exposed_scene_controller_is_forwarded_with_the_fire_key_and_this_process_id()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        await using var started = await StartedForwardingAsync(fixture);
        var press = Press(fixture.ControllerId, 3, DateTimeOffset.UnixEpoch.AddSeconds(5), raw: "{\"action\":\"3\"}");

        await fixture.EventFeed.PublishAsync(press, CancellationToken.None);
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 1);

        var forwarded = fixture.PressRelay.Snapshot().Should().ContainSingle().Subject;
        forwarded.DedupKey.Should().Be(FireDedupKey.ForEventFire(press));
        forwarded.OriginProcessId.Should().Be(fixture.Identity.Local.ProcessId);
        forwarded.LogicalDeviceId.Should().Be(fixture.ControllerId);
        forwarded.ButtonIndex.Should().Be(3);
        fixture.Press.Count("forwarded").Should().Be(1);
    }

    public enum NotForwarded { HeldHere, NoHolder, Unexposed, NotASceneController, NoButtonIndex }

    [Theory]
    [InlineData(NotForwarded.HeldHere)]
    [InlineData(NotForwarded.NoHolder)]
    [InlineData(NotForwarded.Unexposed)]
    [InlineData(NotForwarded.NotASceneController)]
    [InlineData(NotForwarded.NoButtonIndex)]
    public async Task A_press_that_cannot_reach_a_holder_is_not_published(NotForwarded why)
    {
        var fixture = why switch
        {
            NotForwarded.HeldHere => new Fixture(null, withExposedController: true),
            NotForwarded.NoHolder => new Fixture(MatterBridgeLinkHolder.None, withExposedController: true),
            NotForwarded.NotASceneController => new Fixture(Remote, withExposedLight: true),
            _ => new Fixture(Remote, withExposedController: true),
        };
        if (why == NotForwarded.Unexposed) fixture.ExposureEnabled = false;
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await Fixture.SettleAsync(forwarder);
        if (why is not (NotForwarded.HeldHere or NotForwarded.NoHolder)) await fixture.WaitForExposureRefreshesAsync(forwarder, 1);

        var device = why == NotForwarded.NotASceneController ? fixture.LightId : fixture.ControllerId;
        var press = why == NotForwarded.NoButtonIndex
            ? Press(device, 1) with { Payload = new DeviceEventPayload(ButtonIndex: null) }
            : Press(device, 1);
        await fixture.EventFeed.PublishAsync(press, CancellationToken.None);
        await Fixture.SettlePressesAsync(forwarder);

        fixture.PressRelay.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task Two_identical_quick_presses_are_two_publishes_not_one_coalesced_report()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);
        var press = Press(fixture.ControllerId, 1);

        await fixture.EventFeed.PublishAsync(press, CancellationToken.None);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.EventFeed.PublishAsync(press, CancellationToken.None);
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 2);

        fixture.PressRelay.Snapshot().Should().HaveCount(2);
    }

    [Fact]
    public async Task The_event_handler_returns_while_the_relay_is_blocked()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);

        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None).WaitAsync(Patience);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 2), CancellationToken.None).WaitAsync(Patience);
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
    }

    [Fact]
    public async Task A_press_older_than_the_forward_budget_is_dropped_as_stale()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 2), CancellationToken.None);

        fixture.FakeTime.Advance(TimeSpan.FromSeconds(4));
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
        await fixture.WaitForPressOutcomeAsync("stale");

        fixture.PressRelay.Snapshot().Select(press => press.ButtonIndex).Should().Equal(1);
    }

    [Fact]
    public async Task A_press_inside_the_forward_budget_is_still_published()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 2), CancellationToken.None);

        fixture.FakeTime.Advance(TimeSpan.FromSeconds(2));
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 2);

        fixture.Press.Count("stale").Should().Be(0);
    }

    [Fact]
    public async Task A_full_queue_drops_the_oldest_press_and_warns_once()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 0), CancellationToken.None);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);

        for (var button = 1; button <= 66; button++)
            await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, button), CancellationToken.None);
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 65);

        fixture.PressRelay.Snapshot().Select(press => press.ButtonIndex).Should().Equal([0, .. Enumerable.Range(3, 64)]);
        fixture.Press.Count("queue_full").Should().Be(2);
        fixture.Logger.PressWarnings.Should().Be(1, "a burst of drops warns once, not per press");
    }

    [Fact]
    public async Task A_press_queued_before_the_holder_moved_here_is_dropped_at_publish_time()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.BlockFirstPublish = true;
        await using var started = await StartedForwardingAsync(fixture);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None);
        await fixture.PressRelay.FirstPublishStarted.Task.WaitAsync(Patience);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 2), CancellationToken.None);

        fixture.HeldHere = true;
        fixture.PressRelay.ReleaseFirstPublish.TrySetResult();
        await fixture.WaitForPressOutcomeAsync("dropped");

        fixture.PressRelay.Snapshot().Select(press => press.ButtonIndex).Should().Equal(1);
    }

    [Fact]
    public async Task A_press_is_published_while_the_holder_question_is_still_unanswered()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        await using var started = await StartedForwardingAsync(fixture);
        var block = fixture.BlockHolderAsks();
        var asks = fixture.HolderAsks;
        await fixture.AdvanceUntilHolderAsksAsync(started.Forwarder, asks + 1, firstAdvance: TimeSpan.FromSeconds(46));

        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None);
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 1);

        block.TrySetResult();
    }

    [Fact]
    public async Task A_press_with_no_receiver_is_counted_and_does_not_warn()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        fixture.PressRelay.Delivered = false;
        await using var started = await StartedForwardingAsync(fixture);

        for (var button = 1; button <= 3; button++)
            await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, button), CancellationToken.None);
        await fixture.WaitForPressPublishesAsync(started.Forwarder, 3);

        fixture.Press.Count("no_receiver").Should().Be(3);
        fixture.Press.Count("forwarded").Should().Be(0);
        fixture.Logger.PressWarnings.Should().Be(0);
    }

    [Fact]
    public async Task A_press_while_no_holder_is_known_asks_again_early_at_most_every_two_seconds()
    {
        var fixture = new Fixture(MatterBridgeLinkHolder.None, withExposedController: true);
        await using var forwarder = fixture.Create();
        await forwarder.StartAsync(CancellationToken.None);
        await fixture.WaitForHolderAsksAtLeastAsync(1);

        for (var button = 1; button <= 3; button++)
            await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, button), CancellationToken.None);
        await fixture.WaitForHolderAsksAtLeastAsync(2);
        await Fixture.SettleAsync(forwarder);
        fixture.HolderAsks.Should().Be(2, "three quick presses cost one early ask");

        await fixture.AdvancePassesAsync(forwarder, 1);
        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 4), CancellationToken.None);
        await fixture.WaitForHolderAsksAtLeastAsync(3);
        fixture.PressRelay.Snapshot().Should().BeEmpty("a press with no known holder has nowhere to go");
    }

    [Fact]
    public async Task A_stopped_forwarder_no_longer_hears_presses()
    {
        var fixture = new Fixture(Remote, withExposedController: true);
        await using var started = await StartedForwardingAsync(fixture);
        await started.Forwarder.StopAsync(CancellationToken.None);

        await fixture.EventFeed.PublishAsync(Press(fixture.ControllerId, 1), CancellationToken.None);

        fixture.PressRelay.Snapshot().Should().BeEmpty();
    }

    private sealed class Fixture
    {
        private const int MaxAdvanceSteps = 100;
        private readonly Guid userId = Guid.NewGuid();
        private int visibleReads;
        private int holderAsks;
        private int matterReads;
        private readonly bool withExposedLight;
        private readonly bool withExposedController;
        private TaskCompletionSource? holderAskBlock;
        public MatterBridgeLinkHolder Answer { get; set; }

        public bool HeldHere { get; set; }

        public int HolderAsks => Volatile.Read(ref holderAsks);
        public bool ExposureEnabled { get; set; } = true;
        public FakeTimeProvider FakeTime { get; } = new(DateTimeOffset.UnixEpoch);
        public TimeProvider Time { get; }
        public int TimerCreations => ((TruncatingTimeProvider)Time).TimerCreations;

        public void StepWallClock(TimeSpan by) => ((TruncatingTimeProvider)Time).WallOffset += by;

        public void AtNextTimerFiring(Action action) => ((TruncatingTimeProvider)Time).BeforeNextFiring(action);
        public IDeviceReadAccess Read { get; } = Substitute.For<IDeviceReadAccess>();
        public MatterBridgeStateSignal StateSignal { get; } = new();
        public ConcurrentQueue<PluginHostServicesContext> HostServicesContexts { get; } = new();
        public CapturingLogger Logger { get; } = new();
        public ForwardingRelay Relay { get; } = new();
        public ForwardingPressRelay PressRelay { get; } = new();
        public InfrastructureDeviceEventFeed EventFeed { get; } = new(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        public PressMetricsProbe Press { get; } = new();
        public ReplicaProcessIdentity Identity { get; } = new(new FixedReplicaIdentity());
        public Guid ControllerId { get; } = Guid.NewGuid();
        public InfrastructureTypedDeviceStateFeed Feed { get; } = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        public Guid LightId { get; } = Guid.NewGuid();
        public ComputedConfigView<MatterBridgeState> Matter { get; }
        public ComputedConfigView<DeviceState> DeviceStates { get; }
        public int VisibleReadCount => Volatile.Read(ref visibleReads);
        public int MatterReadCount => Volatile.Read(ref matterReads);
        public int MatterFailuresRemaining { get; set; }
        public bool Serving { get; set; } = true;

        public Fixture(MatterBridgeLinkHolder? answer, bool withExposedLight = false, bool withExposedController = false)
        {
            Answer = answer ?? MatterBridgeLinkHolder.None;
            HeldHere = answer is null;
            this.withExposedLight = withExposedLight;
            this.withExposedController = withExposedController;
            Time = new TruncatingTimeProvider(FakeTime);
            Matter = new ComputedConfigView<MatterBridgeState>(ReadMatter);
            DeviceStates = new ComputedConfigView<DeviceState>(() => MatterViews.DeviceStateOf(Devices()));
            Configure();
        }

        public TaskCompletionSource BlockHolderAsks() => holderAskBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TypedDeviceSummaryResponse[] Devices() =>
        [
            .. withExposedLight ? [LightSummary(LightId)] : Array.Empty<TypedDeviceSummaryResponse>(),
            .. withExposedController ? [Summary(ControllerId, "SceneController")] : Array.Empty<TypedDeviceSummaryResponse>(),
        ];

        private void Configure()
        {
            Read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref visibleReads);
                var devices = Devices().ToRecords();
                return Task.FromResult(devices);
            });
        }

        private MatterBridgeState? ReadMatter()
        {
            Interlocked.Increment(ref matterReads);
            if (MatterFailuresRemaining > 0)
            {
                MatterFailuresRemaining--;
                throw new InvalidOperationException("state unavailable");
            }
            return Serving
                ? MatterViews.BridgeState(
                    new MatterBridgeOptions(Enabled: true), ExposureEnabled ? Devices().Select(device => device.Id) : [])
                : null;
        }

        public MatterBridgeLiveStateForwarder Create()
        {
            var gate = Substitute.For<IMatterBridgeLinkGate>();
            gate.IsOwner.Returns(_ => HeldHere);
            var host = Substitute.For<IMatterBridgeIntegrationHost>();
            host.LinkRunning.Returns(_ => HeldHere);
            var linkClient = Substitute.For<IMatterBridgeLinkClient>();
            linkClient.FindHolderAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref holderAsks);
                if (holderAskBlock is { } block) await block.Task.WaitAsync(call.Arg<CancellationToken>());
                return Answer;
            });
            var services = Substitute.For<IPluginHostServices>();
            services.TryGet<IDeviceReadAccess>().Returns(Read);
            var factory = Substitute.For<IPluginHostServicesFactory>();
            factory.CreateAsync(Arg.Do<PluginHostServicesContext>(HostServicesContexts.Enqueue), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(services));
            var resolver = Substitute.For<IPluginSystemUserResolver>();
            resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(userId));
            return new MatterBridgeLiveStateForwarder(Feed, EventFeed, Relay, PressRelay, Identity, Press.Metrics, gate, host, linkClient, Matter, DeviceStates, StateSignal, factory, resolver, Time, Logger);
        }

        public static async Task SettleAsync(MatterBridgeLiveStateForwarder forwarder)
        {
            var requested = forwarder.RequestPass();
            await Spin.UntilAsync(() => forwarder.ParkedPassRequest >= requested, Patience);
        }

        public static async Task SettlePressesAsync(MatterBridgeLiveStateForwarder forwarder)
        {
            var requested = forwarder.RequestPressPass();
            await Spin.UntilAsync(() => forwarder.PressPassesHandled >= requested, Patience);
        }

        private static async Task WaitAsync(Func<bool> condition)
        {
            try { await Spin.UntilAsync(condition, Patience); }
            catch (TimeoutException) { }
        }

        public sealed class Started(MatterBridgeLiveStateForwarder forwarder) : IAsyncDisposable
        {
            public MatterBridgeLiveStateForwarder Forwarder { get; } = forwarder;
            public ValueTask DisposeAsync() => Forwarder.DisposeAsync();
        }

        public async Task WaitForPressPublishesAsync(MatterBridgeLiveStateForwarder forwarder, int count)
        {
            await WaitAsync(() => PressRelay.Snapshot().Length >= count);
            PressRelay.Snapshot().Length.Should().BeGreaterThanOrEqualTo(count);
            await SettlePressesAsync(forwarder);
        }

        public async Task WaitForPressOutcomeAsync(string outcome)
        {
            await WaitAsync(() => Press.Count(outcome) > 0);
            Press.Count(outcome).Should().BeGreaterThan(0);
        }

        public async Task WaitForExposureRefreshesAsync(MatterBridgeLiveStateForwarder forwarder, int count)
        {
            await WaitAsync(() => VisibleReadCount >= count && MatterReadCount >= count);
            await SettleAsync(forwarder);
            VisibleReadCount.Should().Be(count);
        }

        public async Task AdvancePassesAsync(MatterBridgeLiveStateForwarder forwarder, int passes)
        {
            for (var pass = 0; pass < passes; pass++)
            {
                FakeTime.Advance(TimeSpan.FromSeconds(2));
                await SettleAsync(forwarder);
            }
        }

        public async Task WaitForHolderAsksAtLeastAsync(int count)
        {
            await WaitAsync(() => Volatile.Read(ref holderAsks) >= count);
            Volatile.Read(ref holderAsks).Should().BeGreaterThanOrEqualTo(count);
        }

        public async Task AdvanceUntilHolderAsksAsync(
            MatterBridgeLiveStateForwarder forwarder, int count, TimeSpan? firstAdvance = null, TimeSpan? advanceBy = null)
        {
            await WaitUntilParkedOrAskedAsync(forwarder, count);
            if (firstAdvance is { } initial && HolderAsks < count)
            {
                FakeTime.Advance(initial);
                await WaitUntilParkedOrAskedAsync(forwarder, count);
            }
            for (var step = 0; HolderAsks < count && step < MaxAdvanceSteps; step++)
            {
                FakeTime.Advance(advanceBy ?? TimeSpan.FromSeconds(2));
                await WaitUntilParkedOrAskedAsync(forwarder, count);
            }
            HolderAsks.Should().BeGreaterThanOrEqualTo(count);
        }

        public Task WaitUntilParkedAsync(MatterBridgeLiveStateForwarder forwarder) => WaitUntilParkedOrAskedAsync(forwarder, int.MaxValue);

        private async Task WaitUntilParkedOrAskedAsync(MatterBridgeLiveStateForwarder forwarder, int count)
        {
            await WaitAsync(() => HolderAsks >= count || forwarder.ParkedPassRequest >= 0);
            (HolderAsks >= count || forwarder.ParkedPassRequest >= 0).Should().BeTrue("the loop must park on its wait before fake time moves");
        }

        private sealed class TruncatingTimeProvider(FakeTimeProvider inner) : TimeProvider
        {
            private int timerCreations;
            private Action? beforeNextFiring;
            public int TimerCreations => Volatile.Read(ref timerCreations);
            public void BeforeNextFiring(Action action) => Volatile.Write(ref beforeNextFiring, action);
            public TimeSpan WallOffset { get; set; }
            public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + WallOffset;
            public override long GetTimestamp() => inner.GetTimestamp();
            public override long TimestampFrequency => inner.TimestampFrequency;
            public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var truncated = dueTime > TimeSpan.Zero
                    ? TimeSpan.FromMilliseconds(Math.Floor(dueTime.TotalMilliseconds))
                    : dueTime;
                var timer = inner.CreateTimer(firing =>
                {
                    Interlocked.Exchange(ref beforeNextFiring, null)?.Invoke();
                    callback(firing);
                }, state, truncated, period);
                Interlocked.Increment(ref timerCreations);
                return timer;
            }
        }

        private static TypedDeviceSummaryResponse LightSummary(Guid id) => Summary(id, "Light");

        private static TypedDeviceSummaryResponse Summary(Guid id, string deviceType) => new(
            id, "source", "lamp", deviceType, "Online", null, null, null, null, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "Fresh", true,
            new EffectiveDeviceAccessResponse(id, true, true, "Role", null), []);
    }

    private static readonly MatterBridgeLinkHolder Remote = new(MatterBridgeHolderKind.Elsewhere, "remote");

    private sealed class FixedReplicaIdentity : IReplicaIdentity
    {
        public string ReplicaId => "ingest";
    }

    private sealed class ForwardingPressRelay : IMatterBridgeButtonPressRelay
    {
        private int calls;
        public bool BlockFirstPublish { get; set; }
        public bool Delivered { get; set; } = true;
        public TaskCompletionSource FirstPublishStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstPublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<MatterBridgeButtonPress> Published { get; } = [];
        public async ValueTask<bool> TryPublishAsync(MatterBridgeButtonPress press, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref calls);
            if (BlockFirstPublish && call == 1)
            {
                FirstPublishStarted.TrySetResult();
                await ReleaseFirstPublish.Task.WaitAsync(ct);
            }
            lock (Published) Published.Add(press);
            return Delivered;
        }
        public IDisposable Subscribe(Func<MatterBridgeButtonPress, CancellationToken, Task> handler) => new InertMatterBridgeButtonPressRelay().Subscribe(handler);
        public MatterBridgeButtonPress[] Snapshot() { lock (Published) return [.. Published]; }
    }

    private sealed class ForwardingRelay : IMatterBridgeLiveStateRelay
    {
        private int calls;
        public bool BlockFirstPublish { get; set; }
        public TaskCompletionSource FirstPublishStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstPublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TwoPublishes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OnePublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<MatterBridgeLiveState> Published { get; } = [];
        public Action? BeforePublish { get; set; }
        public async ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default)
        {
            BeforePublish?.Invoke();
            var call = Interlocked.Increment(ref calls);
            if (BlockFirstPublish && call == 1)
            {
                FirstPublishStarted.TrySetResult();
                await ReleaseFirstPublish.Task.WaitAsync(ct);
            }
            Published.Add(state);
            OnePublish.TrySetResult();
            if (Published.Count == 2) TwoPublishes.TrySetResult();
            return true;
        }
        public IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) => EmptyDisposable.Instance;
        private sealed class EmptyDisposable : IDisposable { public static readonly EmptyDisposable Instance = new(); public void Dispose() { } }
    }

    private static TypedDeviceSnapshot Snapshot(Guid id, int second) => new(id, "source", "Light", true,
        new Dictionary<string, System.Text.Json.JsonElement>(), DateTimeOffset.UnixEpoch.AddSeconds(second));

    private static IReadOnlyDictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?> Values(int value) =>
        new Dictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?>
        {
            ["brightness"] = new(Reeve.Contracts.Devices.Canonical.CapabilityKind.Number, Number: value),
        };

    private sealed class CapturingLogger : ILogger<MatterBridgeLiveStateForwarder>
    {
        public TaskCompletionSource ExposureRefreshFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pressWarnings;
        public int PressWarnings => Volatile.Read(ref pressWarnings);
        private int publishFailures;
        public int PublishFailures => Volatile.Read(ref publishFailures);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("exposure refresh failed", StringComparison.Ordinal)) ExposureRefreshFailed.TrySetResult();
            if (logLevel >= LogLevel.Warning && message.Contains("publish failed", StringComparison.Ordinal)) Interlocked.Increment(ref publishFailures);
            if (logLevel >= LogLevel.Warning && message.Contains("button press", StringComparison.Ordinal)) Interlocked.Increment(ref pressWarnings);
        }
    }
}

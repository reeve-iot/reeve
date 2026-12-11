using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledAlertSubscriberEndToEndTests(PoolTransport transport)
{
    private const string FixtureTypeId = PooledBlockEngineRig.FixtureTypeId;

    private protected static readonly TimeSpan Guard = PooledBlockEngineRig.Guard;

    [Fact]
    public async Task A_raised_issue_reaches_the_fixture_subscriber_and_its_later_work_reaches_a_granted_facade()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var bus = rig.Live!.Bus;
        var gate = rig.NewGate();
        var alert = PooledAlertRig.Alert("echo", "The door is open.", "Close it.");

        await bus.PublishAsync(alert);
        await rig.Audit.WaitForAsync("subscriber.echo");

        var members = JsonSerializer.SerializeToElement(rig.Audit.Entries.Single(entry => entry.Action == "subscriber.echo").Metadata);
        members.GetProperty("IssueId").GetString().Should().Be(alert.IssueId.ToString());
        members.GetProperty("PluginInstanceId").GetString().Should().Be(alert.PluginInstanceId.ToString());
        members.GetProperty("Code").GetString().Should().Be("echo");
        members.GetProperty("Severity").GetString().Should().Be("Error");
        members.GetProperty("Message").GetString().Should().Be("The door is open.");
        members.GetProperty("FixHint").GetString().Should().Be("Close it.");

        await bus.PublishAsync(PooledAlertRig.Alert("audit-after-return", gate));
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "marker"));
        await rig.Audit.WaitForAsync("subscriber.marker");
        rig.Audit.Actions.Should().NotContain("subscriber.late", "the work after the delivery returned waits for its gate");
        PooledBlockEngineRig.Open(gate);
        await rig.Audit.WaitForAsync("subscriber.late");
    }

    [Fact]
    public async Task An_issue_raised_by_a_pooled_instance_answers_while_a_subscriber_delivery_is_parked()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var bus = rig.Live!.Bus;
        var parked = rig.NewProbe();
        await bus.PublishAsync(PooledAlertRig.Alert("wait-for-cancel", parked.Path));
        await parked.WaitForLineAsync("entered");
        var instanceId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.IssueRegistry.Returns(rig.IssueRegistryFor(instanceId));
        var factory = rig.FixtureFactory();
        var plugin = (PooledPlugin)factory.Create(instanceId, new Dictionary<string, string> { ["emit"] = "issue" }, fakes.Host);
        try
        {
            await plugin.StartAsync(CancellationToken.None).WaitAsync(Guard);

            parked.Lines().Should().Contain("entered").And.NotContain("cancelled");
            rig.Live.Alerts.Rows.Should().ContainSingle(row => row.Payload.Message == "fixture issue", "the raise completed");
        }
        finally
        {
            await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
            await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task A_pooled_subscriber_delivers_an_alert_through_the_located_instance_of_its_own_type()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var fakes = PoolHostFakes.Create();
        var factory = rig.FixtureFactory();
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), fakes.Host);
        try
        {
            await plugin.StartAsync(CancellationToken.None).WaitAsync(Guard);

            await rig.Live!.Bus.PublishAsync(PooledAlertRig.Alert("locate-notify", "The door is open."));
            await rig.Audit.WaitForAsync("located.1");

            await fakes.Events.Received(1).DeviceStateChangedAsync(
                "notifications", Arg.Is<string>(json => json.Contains("The door is open.", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
        }
        finally
        {
            await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
            await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task A_static_a_subscriber_and_a_trigger_of_one_assembly_share_is_one_object()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(PooledLiveParts.FiringTriggerTypeId, ("probe", probe.Path), ("shared", "true"));
        await rig.SyncAsync();
        probe.Lines().Should().Contain("shared:1");

        await rig.Live!.Bus.PublishAsync(PooledAlertRig.Alert("shared"));
        await rig.Audit.WaitForAsync(action => action.StartsWith("subscriber.shared-", StringComparison.Ordinal));

        rig.Audit.Actions.Where(action => action.StartsWith("subscriber.shared-", StringComparison.Ordinal)).Should().Equal(
            ["subscriber.shared-2"], "the subscriber counted in the static the trigger counted in, so both ran in one context");
    }

    [Fact]
    public async Task An_alert_queued_for_a_subscriber_the_update_replaces_reaches_no_class_after_the_swap()
    {
        using var builds = new FixtureBuilds();
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport, (FixtureTypeId, builds.Copy("PluginForPool", appended: null)));
        var bus = rig.Live!.Bus;
        var newer = rig.Owner(FixtureTypeId, builds.Copy("PluginForPool", appended: [0]), "2.0.0");
        var parked = rig.NewProbe();
        await bus.PublishAsync(PooledAlertRig.Alert("wait-for-cancel", parked.Path));
        await parked.WaitForLineAsync("entered");
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "queued"));

        await rig.InstallPartsAsync(newer);
        await parked.WaitForLineAsync("cancelled");
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "after"));
        await rig.Audit.WaitForAsync("subscriber.after");

        rig.Audit.Actions.Should().NotContain("subscriber.queued", "the alert waited behind the parked delivery of the replaced slot and was dropped with it");
    }
}

public sealed class PooledAlertSubscriberEndToEndTestsOverPipes() : PooledAlertSubscriberEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task After_the_pool_is_killed_the_next_alert_is_delivered_on_the_relaunched_pool()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.Pipes);
        var bus = rig.Live!.Bus;
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "before"));
        await rig.Audit.WaitForAsync("subscriber.before");
        var first = await rig.Container.ReplicaAsync();

        var relaunched = await rig.KillAndAwaitRelaunchAsync();
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "after"));
        await rig.Audit.WaitForAsync("subscriber.after");

        relaunched.ReplicaId.Should().NotBe(first.ReplicaId);
        rig.Container.Launcher.Launched.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_alert_raised_between_the_kill_and_the_relaunch_is_delivered_after_the_relaunch()
    {
        var clock = new ObservedTimeProvider();
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.Pipes, clock);
        var bus = rig.Live!.Bus;
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "before")).WaitAsync(Guard);
        await rig.Audit.WaitForAsync("subscriber.before");
        var killed = await rig.Container.ReplicaAsync();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        killed.Lost.Register(() => lost.TrySetResult());
        var restartTimers = clock.CreatedCount(PoolHostContainer.RestartDelay);

        await rig.Container.LosePoolAsync();
        await lost.Task.WaitAsync(Guard);
        await clock.WaitForTimerAsync(PoolHostContainer.RestartDelay, restartTimers + 1);
        var boundTimers = clock.CreatedCount(PooledAlertSubscriber.DeliveryBound);
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "between")).WaitAsync(Guard);
        await clock.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, boundTimers + 1);
        rig.Audit.Actions.Should().NotContain("subscriber.between", "no replica is published before the restart delay ends");
        clock.Advance(PoolHostContainer.RestartDelay);
        await bus.PublishAsync(PooledAlertRig.Alert("audit", "after")).WaitAsync(Guard);
        await rig.Audit.WaitForAsync("subscriber.after");

        rig.Audit.Actions.Where(action => action.StartsWith("subscriber.", StringComparison.Ordinal)).Should().Equal(
            ["subscriber.before", "subscriber.between", "subscriber.after"]);
        (await rig.Container.ReplicaAsync()).ReplicaId.Should().NotBe(killed.ReplicaId);
    }
}

public sealed class PooledAlertSubscriberEndToEndTestsOverWebSocket() : PooledAlertSubscriberEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_subscriber_delivers_an_alert_in_the_connecting_process()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.WebSocket);

        await rig.Live!.Bus.PublishAsync(PooledAlertRig.Alert("process"));

        await rig.Audit.WaitForAsync(action => action.StartsWith("subscriber.process-", StringComparison.Ordinal));

        rig.Audit.Actions.Where(action => action.StartsWith("subscriber.process-", StringComparison.Ordinal)).Should()
            .ContainSingle().Which.Should().Be($"subscriber.process-{rig.Container.ConnectedProcess!.ProcessId}");
    }
}

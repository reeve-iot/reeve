using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledAlertForwardTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static async Task<(PooledAlertRig Rig, RecordingPoolTypeForward Forward, PooledAlertSubscriber Subscriber)> StartAsync(
        bool hostKnown = true, string held = PoolIds.Default)
    {
        var rig = await PooledAlertRig.StartAsync();
        await rig.Scopes.LosePoolAsync();
        var forward = new RecordingPoolTypeForward();
        forward.Answer = (_, _, _, _, _, _) => Task.FromResult(PoolTypeForwardWire.WriteAlertAnswer(new PoolTypeAlertAnswer(PoolTypeAlertOutcomes.Queued)));
        var remote = new FakeRemotePlugins();
        if (hostKnown)
        {
            remote.Hosts[PoolIds.Default] = (BlockForwardingDoubles.Host, BlockForwardingDoubles.PoolReplica);
        }

        var forwarding = new PooledAlertForwarding(new FixedHeldPool(held), () => remote, () => forward);
        return (rig, forward, rig.NewSubscriber(forwarding: forwarding));
    }

    private static Task PublishAsync(PooledAlertSubscriber subscriber, string code) =>
        subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert(code), CancellationToken.None);

    [Fact]
    public async Task An_alert_for_a_pool_another_backend_hosts_is_forwarded_with_the_subscriber_name_and_the_alert_and_opens_no_scope()
    {
        var (rig, forward, subscriber) = await StartAsync();
        await using var _ = rig;

        await PublishAsync(subscriber, "front-door");
        await WaitForSentAsync(forward, 1);

        var sent = forward.Sent.Single();
        sent.Operation.Should().Be(PoolTypeForwardOperations.AlertDeliver);
        sent.Destination.Should().Be(new PoolTypeForwardDestination(BlockForwardingDoubles.Host, PoolIds.Default, BlockForwardingDoubles.PoolReplica, ScopeRig.TypeId));
        sent.Deadline.Should().Be(PooledAlertSubscriber.DeliveryBound);
        var request = PoolTypeForwardWire.ReadAlertRequest(sent.Body);
        request.SubscriberName.Should().Be(PooledAlertRig.SubscriberName);
        request.Delivery.Deserialize(PoolPluginJson.Default.AlertDeliveryRequest)!.Alert.Code.Should().Be("front-door");
        rig.Scopes.Opened.Should().BeEmpty();
        rig.Activated.Should().BeEmpty();
        rig.Log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Theory]
    [InlineData(PoolTypeAlertOutcomes.Full)]
    [InlineData(PoolTypeAlertOutcomes.NoSlot)]
    public async Task An_outcome_other_than_queued_is_logged_as_a_warning_and_the_alert_is_dropped(string outcome)
    {
        var (rig, forward, subscriber) = await StartAsync();
        await using var _ = rig;
        forward.Answer = (_, _, _, _, _, _) => Task.FromResult(PoolTypeForwardWire.WriteAlertAnswer(new PoolTypeAlertAnswer(outcome)));

        await PublishAsync(subscriber, "front-door");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Wait);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("front-door").And.Contain(outcome);
        rig.Scopes.Opened.Should().BeEmpty();
    }

    public static TheoryData<Exception> Failures() => new()
    {
        new PooledPluginCallException(PoolForwardCodes.NotTaken, "nothing ran"),
        new PooledPluginCallException(PoolForwardCodes.NotHost, "no longer the host"),
        new TimeoutException("forward unconfirmed"),
        new PooledPluginCallException(PoolTypeForwardCodes.RequestTooLarge, "too large"),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_forward_that_fails_is_logged_as_a_warning_and_the_alert_is_dropped_and_not_sent_again(Exception failure)
    {
        var (rig, forward, subscriber) = await StartAsync();
        await using var _ = rig;
        forward.Fails(failure);

        await PublishAsync(subscriber, "front-door");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Wait);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("front-door");
        forward.Sent.Should().ContainSingle();
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task An_alert_that_was_forwarded_here_is_not_forwarded_again_when_this_backend_no_longer_holds_the_pool_and_is_dropped_with_one_warning_naming_the_pool()
    {
        var (rig, forward, subscriber) = await StartAsync();
        await using var _ = rig;

        subscriber.TryQueue(PooledAlertRig.Alert("front-door"), forwarded: true).Should().Be(AlertQueueResult.Queued);
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Wait);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain(PoolIds.Default).And.Contain("front-door");
        forward.Sent.Should().BeEmpty();
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_with_no_known_host_is_answered_with_the_refusal_as_before_and_nothing_is_forwarded()
    {
        var (rig, forward, subscriber) = await StartAsync(hostKnown: false);
        await using var _ = rig;
        rig.Scopes.Refusals.RefusingPool(PoolIds.Default, "The plugin type 'scope.fixture' runs in the pool 'default', which no replica hosts now. This replica cannot reach it (not_pool_host).");

        await PublishAsync(subscriber, "front-door");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Wait);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("which no replica hosts now");
        forward.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_the_rule_does_not_hold_is_not_forwarded_even_when_a_host_is_known()
    {
        var (rig, forward, subscriber) = await StartAsync(held: "another-pool");
        await using var _ = rig;
        rig.Scopes.Refusals.RefusingPool(PoolIds.Default, "refused by the table");

        await PublishAsync(subscriber, "front-door");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Wait);

        forward.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Alerts_are_forwarded_one_at_a_time_in_the_order_they_were_queued()
    {
        var (rig, forward, subscriber) = await StartAsync();
        await using var _ = rig;
        var first = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        forward.Answer = (_, _, _, _, _, _) =>
            Interlocked.Increment(ref calls) == 1
                ? first.Task
                : Task.FromResult(PoolTypeForwardWire.WriteAlertAnswer(new PoolTypeAlertAnswer(PoolTypeAlertOutcomes.Queued)));

        await PublishAsync(subscriber, "one");
        await PublishAsync(subscriber, "two");
        await WaitForSentAsync(forward, 1);
        forward.Sent.Should().ContainSingle("the second alert waits behind the first");
        first.SetResult(PoolTypeForwardWire.WriteAlertAnswer(new PoolTypeAlertAnswer(PoolTypeAlertOutcomes.Queued)));
        await WaitForSentAsync(forward, 2);

        forward.Sent.Select(sent => PoolTypeForwardWire.ReadAlertRequest(sent.Body).Delivery.Deserialize(PoolPluginJson.Default.AlertDeliveryRequest)!.Alert.Code)
            .Should().Equal("one", "two");
    }

    private static Task WaitForSentAsync(RecordingPoolTypeForward forward, int count) => forward.WhenSentAsync(count).WaitAsync(Wait);
}

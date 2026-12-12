using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledAlertSubscriberTests
{
    private static readonly TimeSpan Guard = PooledAlertRig.Guard;

    private static Task PublishAsync(PooledAlertSubscriber subscriber, string code, string message = "Something went wrong.", string? fixHint = null) =>
        subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert(code, message, fixHint), CancellationToken.None);

    private static string[] CodesOf(PooledAlertRig rig) => [.. rig.Delivered.Select(entry => entry.Alert.Code)];

    [Fact]
    public async Task Publishing_returns_before_the_pool_answered_a_delivery()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnDeliver = async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            answered.TrySetResult();
        };
        var subscriber = rig.NewSubscriber();

        var published = PublishAsync(subscriber, "parked");
        await rig.WaitForDeliveriesAsync(1);

        published.IsCompletedSuccessfully.Should().BeTrue();
        answered.Task.IsCompleted.Should().BeFalse("the pool is still holding the delivery");
        release.SetResult();
        await answered.Task.WaitAsync(Guard);
    }

    [Fact]
    public async Task Alerts_of_one_slot_are_delivered_in_the_order_they_were_published()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        var codes = Enumerable.Range(0, 8).Select(index => $"code-{index}").ToArray();

        foreach (var code in codes)
        {
            await PublishAsync(subscriber, code);
        }

        await rig.WaitForDeliveriesAsync(codes.Length);
        CodesOf(rig).Should().Equal(codes);
    }

    [Fact]
    public async Task The_first_alert_opens_the_scope_with_the_slot_s_facade_and_activates_the_class_once()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var host = PoolHostFakes.Create().Host;
        var subscriber = rig.NewSubscriber(host);
        rig.Scopes.Opened.Should().BeEmpty("a subscriber that was built opens nothing");

        await PublishAsync(subscriber, "one");
        await PublishAsync(subscriber, "two");
        await PublishAsync(subscriber, "three");
        await rig.WaitForDeliveriesAsync(3);

        var opened = rig.Scopes.Opened.Should().ContainSingle().Subject;
        opened.SubjectId.Should().Be(PluginExtensionGrantScope.DeriveInstanceId(ScopeRig.TypeId));
        opened.Grant.PluginTypeId.Should().Be(ScopeRig.TypeId);
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scopes.FileLists.Asked.Should().ContainSingle().Which.Should().Be(rig.Owner.AssemblyPath);
        rig.Scopes.Bindings.Find(opened.BindingId, rig.Scopes.Replica.ReplicaId)!.HostServices.Should().BeSameAs(host);
        var (activation, activatedBinding) = rig.Activated.Should().ContainSingle().Subject;
        activation.SubscriberType.Should().Be(PooledAlertRig.SubscriberName);
        activatedBinding.Should().Be(opened.BindingId);
        rig.Delivered.Select(entry => entry.BindingId).Should().OnlyContain(binding => binding == opened.BindingId);
        var options = rig.Scopes.Calls.OptionsOf(AlertTargets.Deliver)[0];
        options.Deadline.Should().Be(PooledAlertSubscriber.DeliveryBound);
        options.Owner.Should().Be(PoolOwners.Type(ScopeRig.TypeId));
        options.Class.Should().Be(PoolCallClass.Normal);
        rig.Scopes.Calls.OptionsOf(AlertTargets.Activate).Should().ContainSingle().Which.Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task An_alert_on_a_replica_that_does_not_host_the_pool_is_answered_with_the_refusal_without_the_wait_for_a_replica()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        await rig.Scopes.LosePoolAsync();
        rig.Scopes.Refusals.RefusingPool(PoolIds.Default, "The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);
        var subscriber = rig.NewSubscriber();

        await PublishAsync(subscriber, "front-door");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(TimeSpan.FromSeconds(60));

        rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound).Should().Be(armed, "the subscriber did not wait for a replica");
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("front-door").And.Contain("hosted by replica 'reeve-1'");
        rig.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hung_delivery_ends_at_its_bound_and_the_next_alert_is_delivered()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        rig.OnDeliver = (request, _, token) =>
            request.Alert.Code == "hung" ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "warm-up");
        await rig.WaitForDeliveriesAsync(1);
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);

        await PublishAsync(subscriber, "hung");
        await PublishAsync(subscriber, "next");
        await rig.WaitForDeliveriesAsync(2);
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);
        rig.Scopes.Time.Advance(PooledAlertSubscriber.DeliveryBound);
        await rig.WaitForDeliveriesAsync(3);

        CodesOf(rig).Should().Equal("warm-up", "hung", "next");
        rig.Activated.Should().ContainSingle();
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain("hung").And.Contain(PoolCallCodes.DeadlineExceeded).And.Contain(nameof(TimeoutException));
    }

    [Fact]
    public async Task A_failed_delivery_is_logged_without_the_alert_s_text_and_the_next_alert_is_delivered()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        const string secret = "the front door code is 4711";
        rig.OnDeliver = (request, _, _) => request.Alert.Code == "bad"
            ? throw new PoolCallException("plugin_failed", $"The subscriber threw while handling {secret}.")
            : Task.CompletedTask;
        var subscriber = rig.NewSubscriber();

        await PublishAsync(subscriber, "bad", message: secret, fixHint: "unlock with 4711");
        await PublishAsync(subscriber, "good");
        await rig.WaitForDeliveriesAsync(2);
        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);

        CodesOf(rig).Should().Equal("bad", "good");
        var warning = rig.Log.At(LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Should().Contain("bad").And.Contain(ScopeRig.TypeId).And.Contain(PooledAlertRig.SubscriberName);
        rig.Log.Everything().Should().NotContain(line => line.Contains("4711") || line.Contains(secret));
    }

    [Fact]
    public async Task A_failed_activation_is_tried_again_at_the_next_alert()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var attempts = 0;
        rig.OnActivate = (_, _, _) => Interlocked.Increment(ref attempts) == 1
            ? throw new PoolCallException("factory_failed", "The class cannot be constructed.")
            : Task.CompletedTask;
        var subscriber = rig.NewSubscriber();

        await PublishAsync(subscriber, "first");
        await rig.Scopes.WaitForClosedAsync(1);
        await PublishAsync(subscriber, "second");
        await rig.WaitForDeliveriesAsync(1);

        CodesOf(rig).Should().Equal("second");
        rig.Activated.Should().HaveCount(2);
        rig.Scopes.Opened.Should().HaveCount(2);
        rig.Scopes.Closed.Single().BindingId.Should().Be(rig.Scopes.Opened.First().BindingId, "a failed activation closes its scope");
        rig.Delivered.Single().BindingId.Should().Be(rig.Scopes.Opened.Last().BindingId);
    }

    [Fact]
    public async Task An_alert_raised_while_no_replica_is_published_is_delivered_when_one_is_published()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);

        await PublishAsync(subscriber, "waiting");
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);
        rig.Scopes.Opened.Should().BeEmpty();
        await rig.Scopes.ConnectNewPoolAsync(2);
        await rig.WaitForDeliveriesAsync(1);

        CodesOf(rig).Should().Equal("waiting");
        rig.Log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task Alerts_raised_while_no_replica_is_published_are_delivered_in_order()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);
        var codes = Enumerable.Range(0, 5).Select(index => $"code-{index}").ToArray();

        foreach (var code in codes)
        {
            await PublishAsync(subscriber, code);
        }

        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);
        await rig.Scopes.ConnectNewPoolAsync(2);
        await rig.WaitForDeliveriesAsync(codes.Length);

        CodesOf(rig).Should().Equal(codes);
        rig.Scopes.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task An_alert_is_dropped_when_no_replica_is_published_within_the_delivery_bound()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await rig.Scopes.LosePoolAsync();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);

        await PublishAsync(subscriber, "lost");
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);
        rig.Scopes.Time.Advance(PooledAlertSubscriber.DeliveryBound);
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Guard);

        rig.Scopes.Opened.Should().BeEmpty();
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain("lost").And.Contain(ScopeRig.TypeId).And.Contain(PooledAlertRig.SubscriberName);
        await rig.Scopes.PassGraceAsync();
        await rig.Scopes.ConnectNewPoolAsync(2);
        await PublishAsync(subscriber, "later");
        await rig.WaitForDeliveriesAsync(1);
        CodesOf(rig).Should().Equal("later");
    }

    [Fact]
    public async Task An_open_after_the_check_fails_at_once_when_the_pool_that_connects_from_outside_is_lost_in_between()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var second = rig.Scopes.AddPool("second");
        await second.PublishAsync();
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");
        var seen = rig.Scopes.Replicas.TryGetLocal("second")!;
        await second.LoseAsync();
        var subscriber = rig.NewSubscriber(replicas: new StaleReplicas(rig.Scopes.Replicas, "second", seen));
        var timersBefore = rig.Scopes.Time.CreatedCount(PooledPlugin.PoolComesUp);

        await PublishAsync(subscriber, "between");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Guard);

        rig.Scopes.Opened.Should().BeEmpty();
        rig.Scopes.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(timersBefore);
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain("between").And.Contain("open").And.Contain(PluginCallCodes.PoolNotRunning);
        CodesOf(rig).Should().BeEmpty();
    }

    [Fact]
    public async Task A_retired_subscriber_stops_waiting_for_a_replica()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await rig.Scopes.LosePoolAsync();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);
        await PublishAsync(subscriber, "waiting");
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);

        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);

        rig.Scopes.Opened.Should().BeEmpty();
        rig.Log.At(LogLevel.Warning).Should().BeEmpty("a retired subscriber does not report a drop");
        CodesOf(rig).Should().BeEmpty();
    }

    [Fact]
    public async Task OnAlertRaisedAsync_returns_while_the_pump_waits_for_a_replica()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await rig.Scopes.LosePoolAsync();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);

        var published = PublishAsync(subscriber, "waiting");
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);

        published.IsCompletedSuccessfully.Should().BeTrue();
        CodesOf(rig).Should().BeEmpty();
    }

    [Fact]
    public async Task A_slot_whose_scope_ended_opens_a_new_one_at_the_next_alert()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "before");
        await rig.WaitForDeliveriesAsync(1);
        var first = rig.Scopes.Opened.Single();

        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();
        rig.Scopes.Bindings.UnbindReplica(rig.Scopes.Replica.ReplicaId);
        await rig.Scopes.ConnectNewPoolAsync(2);
        await PublishAsync(subscriber, "after");
        await rig.WaitForDeliveriesAsync(2);

        CodesOf(rig).Should().Equal("before", "after");
        rig.Scopes.Opened.Should().HaveCount(2);
        rig.Activated.Should().HaveCount(2);
        rig.Delivered.Last().BindingId.Should().NotBe(first.BindingId);
    }

    [Fact]
    public async Task The_sixty_fifth_queued_alert_is_dropped_with_a_warning()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnDeliver = async (_, _, token) => await release.Task.WaitAsync(token);
        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "taken");
        await rig.WaitForDeliveriesAsync(1);

        for (var index = 0; index < PooledAlertSubscriber.MaxQueued; index++)
        {
            await PublishAsync(subscriber, $"queued-{index}");
        }

        rig.Log.At(LogLevel.Warning).Should().BeEmpty("the queue holds MaxQueued alerts");
        await PublishAsync(subscriber, "overflow");
        release.SetResult();
        await rig.WaitForDeliveriesAsync(1 + PooledAlertSubscriber.MaxQueued);

        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain("overflow").And.Contain(ScopeRig.TypeId).And.Contain(PooledAlertRig.SubscriberName);
        CodesOf(rig).Should().HaveCount(1 + PooledAlertSubscriber.MaxQueued).And.NotContain("overflow");
    }

    [Fact]
    public async Task Disposing_cancels_a_delivery_in_flight_drops_the_queue_and_completes_when_the_scope_closed()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        rig.OnDeliver = (_, _, token) => Task.Delay(Timeout.Infinite, token);
        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "in-flight");
        await PublishAsync(subscriber, "queued-1");
        await PublishAsync(subscriber, "queued-2");
        await rig.WaitForDeliveriesAsync(1);

        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);

        rig.Scopes.Closed.Should().ContainSingle().Which.BindingId.Should().Be(rig.Scopes.Opened.Single().BindingId);
        CodesOf(rig).Should().Equal("in-flight");
        rig.Log.At(LogLevel.Information).Should().ContainSingle().Which.Should().StartWith("2 queued alerts");
        await PublishAsync(subscriber, "after");
        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);
        CodesOf(rig).Should().Equal("in-flight");
        rig.Scopes.Closed.Should().ContainSingle();
    }

    [Fact]
    public async Task Disposing_a_subscriber_that_never_received_an_alert_calls_nothing()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var subscriber = rig.NewSubscriber();

        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);

        rig.Scopes.Opened.Should().BeEmpty();
        rig.Scopes.Closed.Should().BeEmpty();
        rig.Log.At(LogLevel.Information).Should().BeEmpty();
    }

    [Theory]
    [InlineData("open")]
    [InlineData("activate")]
    [InlineData("deliver")]
    public async Task A_failure_is_logged_with_its_code_and_type_and_without_the_pool_s_message(string step)
    {
        await using var rig = await PooledAlertRig.StartAsync();
        const string poolMessage = "the pool says the garage code 9921 failed";
        switch (step)
        {
            case "open":
                rig.Scopes.FailOpen = true;
                break;
            case "activate":
                rig.OnActivate = (_, _, _) => throw new PoolCallException("plugin_failed", poolMessage);
                break;
            default:
                rig.OnDeliver = (_, _, _) => throw new PoolCallException("plugin_failed", poolMessage);
                break;
        }

        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "boom");
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Guard);
        await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);

        var warning = rig.Log.At(LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Should().Contain("plugin_failed").And.Contain(nameof(PooledPluginCallException)).And.Contain("boom");
        warning.Should().Contain(ScopeRig.TypeId).And.Contain(PooledAlertRig.SubscriberName);
        rig.Log.Everything().Should().NotContain(line => line.Contains("9921") || line.Contains("fixture refuses"));
    }

    [Fact]
    public async Task An_alert_for_a_type_in_the_second_pool_is_dropped_after_the_delivery_bound_while_only_default_is_published()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");
        var subscriber = rig.NewSubscriber();
        var armed = rig.Scopes.Time.CreatedCount(PooledAlertSubscriber.DeliveryBound);

        await PublishAsync(subscriber, "elsewhere");
        await rig.Scopes.Time.WaitForTimerAsync(PooledAlertSubscriber.DeliveryBound, armed + 1);
        rig.Scopes.Time.Advance(PooledAlertSubscriber.DeliveryBound);
        await rig.Log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(Guard);

        rig.Scopes.Opened.Should().BeEmpty();
        rig.Log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain("elsewhere").And.Contain(ScopeRig.TypeId).And.Contain(PooledAlertRig.SubscriberName);
    }

    [Fact]
    public async Task The_next_alert_after_the_type_moved_is_delivered_in_the_second_pool_through_a_new_scope()
    {
        await using var rig = await PooledAlertRig.StartAsync();
        var second = rig.Scopes.AddPool("second");
        await second.PublishAsync();
        var subscriber = rig.NewSubscriber();
        await PublishAsync(subscriber, "before");
        await rig.WaitForDeliveriesAsync(1);
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");

        var ended = await rig.Scopes.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(Guard);
        await PublishAsync(subscriber, "after");
        await rig.WaitForDeliveriesAsync(2);

        ended.Should().Be(1);
        CodesOf(rig).Should().Equal("before", "after");
        rig.Scopes.OpenedIn.Select(entry => entry.PoolId).Should().Equal(PoolIds.Default, "second");
        rig.Activated.Should().HaveCount(2);
    }
}

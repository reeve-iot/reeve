using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;

public sealed class FeedHostEndpointsTests
{
    private static readonly TimeSpan Guard = FeedEndpointRig.Guard;

    private static string StateOf(int number) => $$"""{"n":{{number}}}""";

    private static int NumberOf(StateDeliveryRequest request) =>
        JsonElement.Parse(request.Snapshot.StateJson!).GetProperty("n").GetInt32();

    private static async Task<string> CodeOfAsync(Func<Task> action) => (await Assert.ThrowsAsync<PoolCallException>(action)).Code;

    [Fact]
    public async Task A_published_state_reaches_the_pool_with_every_field()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscriptionId = await rig.SubscribeAsync(bound);
        var canonical = new Dictionary<string, string?> { ["on"] = "true", ["level"] = null };
        var observed = new DateTimeOffset(2026, 12, 2, 9, 14, 58, TimeSpan.Zero);

        await bound.PublishStateAsync("0xabc", StateOf(1), canonical, observed);

        var arrived = (await rig.StateArrivals.WaitForAsync(1)).Single();
        arrived.InstanceId.Should().Be(bound.Binding.SubjectId);
        arrived.SubscriptionId.Should().Be(subscriptionId);
        arrived.Snapshot.LogicalDeviceId.Should().Be(FeedEndpointRig.DeviceId);
        arrived.Snapshot.SourceId.Should().Be("0xabc");
        arrived.Snapshot.StateJson.Should().Be(StateOf(1));
        arrived.Snapshot.CapturedAtUtc.Should().Be(new DateTimeOffset(2026, 12, 2, 9, 15, 0, TimeSpan.Zero));
        arrived.Snapshot.SourceTimestampUtc.Should().Be(observed);
        arrived.Snapshot.CanonicalState.Should().BeEquivalentTo(canonical);
        rig.Calls.OwnersOf(FeedTargets.State).Should().Equal(PoolOwners.Instance(bound.Binding.SubjectId));
        rig.Calls.UrgencyOf(FeedTargets.State).Should().Equal(false);
    }

    [Fact]
    public async Task A_published_typed_state_reaches_the_pool_with_its_properties()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscriptionId = await rig.SubscribeAsync(bound, FeedKind.Typed);
        using var document = JsonDocument.Parse("""{"locked":true,"battery":87.5,"label":"front","nested":{"a":[1,2]},"nothing":null}""");
        var properties = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());

        await bound.PublishTypedAsync("0xlock", "lock", true, properties);

        var arrived = (await rig.TypedArrivals.WaitForAsync(1)).Single();
        arrived.InstanceId.Should().Be(bound.Binding.SubjectId);
        arrived.SubscriptionId.Should().Be(subscriptionId);
        arrived.Snapshot.LogicalDeviceId.Should().Be(FeedEndpointRig.DeviceId);
        arrived.Snapshot.SourceId.Should().Be("0xlock");
        arrived.Snapshot.DeviceType.Should().Be("lock");
        arrived.Snapshot.Online.Should().BeTrue();
        arrived.Snapshot.Properties.Keys.Should().BeEquivalentTo(properties.Keys);
        foreach (var (key, value) in properties)
        {
            arrived.Snapshot.Properties[key].GetRawText().Should().Be(value.GetRawText());
        }

        rig.Calls.OwnersOf(FeedTargets.Typed).Should().Equal(PoolOwners.Instance(bound.Binding.SubjectId));
        rig.Calls.UrgencyOf(FeedTargets.Typed).Should().Equal(false);
        rig.StateArrivals.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Updates_of_one_subscription_arrive_one_at_a_time_in_order()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var running = 0;
        var overlapped = false;
        rig.OnState = async (_, _) =>
        {
            if (Interlocked.Increment(ref running) > 1)
            {
                overlapped = true;
            }

            await Task.Yield();
            Interlocked.Decrement(ref running);
            return new FeedDeliveryResponse(true);
        };
        await rig.SubscribeAsync(bound);

        for (var number = 0; number < 20; number++)
        {
            await bound.PublishStateAsync($"source-{number}", StateOf(number));
        }

        var arrived = await rig.StateArrivals.WaitForAsync(20);
        arrived.Select(NumberOf).Should().Equal(Enumerable.Range(0, 20));
        overlapped.Should().BeFalse();
    }

    [Fact]
    public async Task A_slow_handler_sees_the_first_state_and_then_only_what_the_queue_keeps_of_a_source()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnState = async (_, _) =>
        {
            await release.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            return new FeedDeliveryResponse(true);
        };
        await rig.SubscribeAsync(bound);
        const int Published = 300;

        try
        {
            await bound.PublishStateAsync("0xabc", StateOf(0));
            await rig.StateArrivals.WaitForAsync(1);
            for (var number = 1; number < Published; number++)
            {
                await bound.PublishStateAsync("0xabc", StateOf(number));
            }

            await bound.PublishStateAsync("0xother", StateOf(1000));
        }
        finally
        {
            release.TrySetResult();
        }

        var arrived = (await rig.StateArrivals.WaitForAsync(257)).Select(NumberOf).ToList();
        arrived.Should().Equal([0, .. Enumerable.Range(2, 254), Published - 1, 1000]);
    }

    [Fact]
    public async Task A_handler_that_never_returns_is_cancelled_and_the_next_update_arrives()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnState = async (request, cancellationToken) =>
        {
            if (NumberOf(request) != 1)
            {
                return new FeedDeliveryResponse(true);
            }

            var never = new TaskCompletionSource();
            entered.TrySetResult();
            try
            {
                await never.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return new FeedDeliveryResponse(true);
        };
        await rig.SubscribeAsync(bound);

        await bound.PublishStateAsync("0xabc", StateOf(1));
        await entered.Task.WaitAsync(Guard);
        cancelled.Task.IsCompleted.Should().BeFalse();
        rig.Clock.Advance(PooledFeedLimits.DeliveryDeadline);

        await cancelled.Task.WaitAsync(Guard);
        await bound.PublishStateAsync("0xabc", StateOf(2));
        var arrived = await rig.StateArrivals.WaitForAsync(2);
        NumberOf(arrived[1]).Should().Be(2);
        var warnings = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Message.Should().Contain(bound.Binding.SubjectId.ToString("N")).And.Contain("0xabc");
        warnings[0].Message.Should().NotContain(StateOf(1));
    }

    [Fact]
    public async Task Deadline_warnings_of_one_subscription_come_at_most_once_a_minute()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var cancelled = new Arrivals();
        var entered = new Arrivals();
        rig.OnState = async (request, cancellationToken) =>
        {
            if (NumberOf(request) is 1 or 2 or 4)
            {
                var never = new TaskCompletionSource();
                entered.Add();
                try
                {
                    await never.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancelled.Add();
                    throw;
                }
            }

            return new FeedDeliveryResponse(true);
        };
        await rig.SubscribeAsync(bound);

        async Task ExpireAsync(int number)
        {
            await bound.PublishStateAsync("0xabc", StateOf(number));
            await entered.WaitForAsync();
            rig.Clock.Advance(PooledFeedLimits.DeliveryDeadline);
            await cancelled.WaitForAsync();
        }

        await ExpireAsync(1);
        await ExpireAsync(2);
        await bound.PublishStateAsync("0xabc", StateOf(3));
        await rig.StateArrivals.WaitForAsync(3);
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(1);

        await ExpireAsync(4);
        await bound.PublishStateAsync("0xabc", StateOf(5));
        await rig.StateArrivals.WaitForAsync(5);
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(2);
    }

    [Fact]
    public async Task A_state_too_large_for_a_frame_is_logged_and_dropped_and_the_next_one_arrives()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);

        await bound.PublishStateAsync("0xabc", new string('x', 1024 * 1024 + 1));
        await bound.PublishStateAsync("0xabc", StateOf(2));

        var arrived = await rig.StateArrivals.WaitForAsync(1);
        NumberOf(arrived[0]).Should().Be(2);
        var warnings = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Message.Should().Contain(bound.Binding.SubjectId.ToString("N")).And.Contain("0xabc");
        warnings[0].Message.Should().NotContain("xxxxxxxx");
    }

    [Fact]
    public async Task A_value_that_cannot_be_carried_is_logged_and_dropped_and_the_next_one_arrives()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound, FeedKind.Typed);

        await bound.PublishTypedAsync("0xlock", "lock", true, new Dictionary<string, JsonElement> { ["broken"] = default });
        await bound.PublishTypedAsync("0xlock", "lock", true, new Dictionary<string, JsonElement> { ["fine"] = JsonSerializer.SerializeToElement(1) });

        var arrived = await rig.TypedArrivals.WaitForAsync(1);
        arrived[0].Snapshot.Properties.Keys.Should().Equal("fine");
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task A_stuck_subscription_does_not_hold_back_another_subscription_of_the_instance()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid stuckId = default;
        rig.OnState = async (request, _) =>
        {
            if (request.SubscriptionId == stuckId)
            {
                await stuck.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            }

            return new FeedDeliveryResponse(true);
        };
        stuckId = await rig.SubscribeAsync(bound);
        var freeId = await rig.SubscribeAsync(bound);

        try
        {
            await bound.PublishStateAsync("0xabc", StateOf(1));
            await rig.StateArrivals.WaitForAsync(2);
            await bound.PublishStateAsync("0xabc", StateOf(2));

            var arrived = await rig.StateArrivals.WaitForAsync(3);
            arrived.Where(request => request.SubscriptionId == freeId).Select(NumberOf).Should().Equal(1, 2);
            arrived.Where(request => request.SubscriptionId == stuckId).Select(NumberOf).Should().Equal(1);
        }
        finally
        {
            stuck.TrySetResult();
        }
    }

    [Fact]
    public async Task An_answer_of_not_known_ends_the_subscription()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        rig.OnState = (_, _) => Task.FromResult(new FeedDeliveryResponse(false));
        await rig.SubscribeAsync(bound);

        await bound.PublishStateAsync("0xabc", StateOf(1));
        await rig.StateArrivals.WaitForAsync(1);
        await bound.State.Unsubscribed.WaitAsync(Guard);

        await bound.PublishStateAsync("0xabc", StateOf(2));
        rig.Calls.CountOf(FeedTargets.State).Should().Be(1);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
        bound.State.Held.Should().Be(0);
    }

    [Fact]
    public async Task Unsubscribe_ends_deliveries_and_an_unknown_id_does_nothing()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscriptionId = await rig.SubscribeAsync(bound);
        await bound.PublishStateAsync("0xabc", StateOf(1));
        await rig.StateArrivals.WaitForAsync(1);

        await rig.UnsubscribeAsync(bound, subscriptionId);
        await rig.UnsubscribeAsync(bound, subscriptionId);
        await rig.UnsubscribeAsync(bound, Guid.NewGuid());

        await bound.State.Unsubscribed.WaitAsync(Guard);
        await bound.PublishStateAsync("0xabc", StateOf(2));
        rig.Calls.CountOf(FeedTargets.State).Should().Be(1);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
    }

    [Fact]
    public async Task The_subscription_after_the_limit_is_refused_and_never_reaches_the_feed()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var other = rig.Bind();
        for (var index = 0; index < PooledFeedLimits.MaxSubscriptionsPerInstance; index++)
        {
            await rig.SubscribeAsync(bound, index % 2 == 0 ? FeedKind.State : FeedKind.Typed);
        }

        var stateRefusal = await Assert.ThrowsAsync<PoolCallException>(() => rig.SubscribeAsync(bound));
        var typedRefusal = await Assert.ThrowsAsync<PoolCallException>(() => rig.SubscribeAsync(bound, FeedKind.Typed));

        foreach (var refusal in new[] { stateRefusal, typedRefusal })
        {
            refusal.Code.Should().Be(HostFaultCodes.LimitReached);
            refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Subscriptions);
            refusal.Data[HostFaultData.Limit].Should().Be(PooledFeedLimits.MaxSubscriptionsPerInstance.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        (bound.State.Subscriptions + bound.Typed.Subscriptions).Should().Be(PooledFeedLimits.MaxSubscriptionsPerInstance);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(PooledFeedLimits.MaxSubscriptionsPerInstance);
        await rig.SubscribeAsync(other);
        rig.Handles.Count<PooledFeedSubscription>(other.Binding).Should().Be(1);
    }

    [Fact]
    public async Task A_subscription_id_the_instance_already_holds_is_refused_and_subscribes_nothing_more()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscriptionId = await rig.SubscribeAsync(bound);

        var code = await CodeOfAsync(() => rig.SubscribeWithAsync(bound, subscriptionId, FeedKind.State));

        code.Should().Be(HostFaultCodes.ArgumentInvalid);
        bound.State.Subscriptions.Should().Be(1);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(1);
    }

    [Fact]
    public async Task An_instance_without_devices_read_is_refused_facade_not_granted()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind(grantsDevicesRead: false);

        var code = await CodeOfAsync(() => rig.SubscribeAsync(bound));

        code.Should().Be(HostFaultCodes.FacadeNotGranted);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Unbinding_the_instance_unsubscribes_from_the_feed()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        await rig.SubscribeAsync(bound, FeedKind.Typed);
        bound.State.Held.Should().Be(1);
        bound.Typed.Held.Should().Be(1);

        rig.Bindings.Unbind(bound.Binding);

        await bound.State.Unsubscribed.WaitAsync(Guard);
        await bound.Typed.Unsubscribed.WaitAsync(Guard);
        bound.State.Held.Should().Be(0);
        bound.Typed.Held.Should().Be(0);
        await bound.PublishStateAsync("0xabc", StateOf(1));
        rig.Calls.CountOf(FeedTargets.State).Should().Be(0);
    }

    [Fact]
    public async Task Unbinding_the_instance_has_released_its_subscriptions_when_it_returns()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        await rig.SubscribeAsync(bound, FeedKind.Typed);

        rig.Bindings.Unbind(bound.Binding);

        bound.State.Held.Should().Be(0);
        bound.Typed.Held.Should().Be(0);
    }

    [Fact]
    public async Task Disposing_the_host_services_right_after_unbinding_logs_no_leaked_subscription()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        await rig.SubscribeAsync(bound, FeedKind.Typed);
        var logger = new RecordingLogger();
        var services = new PluginHostServices(
            Substitute.For<IPluginAuditSink>(),
            Substitute.For<IDeviceEventSink>(),
            Substitute.For<IMemoryCache>(),
            logger,
            Substitute.For<IPluginIssueRegistry>(),
            Substitute.For<IPluginDataProtector>(),
            "replica",
            [],
            PluginDeviceTypeScope.AllTypes,
            new Dictionary<Type, object>(),
            bound.ScopedFeeds);

        rig.Bindings.Unbind(bound.Binding);
        await services.DisposeAsync();

        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_pool_that_is_not_running_drops_updates_without_failing_the_publisher()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        rig.PoolStops();

        var publish = () => bound.PublishStateAsync("0xabc", StateOf(1));
        await publish.Should().NotThrowAsync();
        await rig.LookedUpWhileStopped.WaitAsync(Guard);
        rig.PoolReturns();
        await bound.PublishStateAsync("0xabc", StateOf(2));

        var arrived = await rig.StateArrivals.WaitForAsync(1);
        arrived.Select(NumberOf).Should().Equal(2);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Every_subscription_stuck_in_its_handler_leaves_the_instance_a_call_slot()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnState = async (_, _) =>
        {
            await stuck.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            return new FeedDeliveryResponse(true);
        };
        for (var index = 0; index < PooledFeedLimits.MaxSubscriptionsPerInstance; index++)
        {
            await rig.SubscribeAsync(bound);
        }

        try
        {
            await bound.PublishStateAsync("0xabc", StateOf(1));
            await rig.StateArrivals.WaitForAsync(PooledFeedLimits.MaxSubscriptionsPerInstance);

            var ping = rig.Calls.CallAsync(
                FeedEndpointRig.PingTarget,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(Owner: PoolOwners.Instance(bound.Binding.SubjectId)),
                CancellationToken.None);

            await ping.WaitAsync(Guard);
        }
        finally
        {
            stuck.TrySetResult();
        }
    }

    [Fact]
    public async Task A_kind_that_is_neither_state_nor_typed_cannot_be_sent_and_opens_nothing()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();

        var code = await CodeOfAsync(() => rig.SubscribeWithAsync(bound, Guid.NewGuid(), (FeedKind)7));

        code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
        (bound.State.Subscriptions + bound.Typed.Subscriptions).Should().Be(0);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("\"1\"")]
    [InlineData("\"State, Typed\"")]
    [InlineData("\"State,Typed\"")]
    public async Task A_numeric_kind_that_arrives_as_raw_json_is_refused_as_malformed_and_opens_nothing(string kind)
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var payload = $$"""{"instanceId":"{{bound.Binding.SubjectId}}","subscriptionId":"{{Guid.NewGuid()}}","kind":{{kind}}}""";

        var code = await CodeOfAsync(() => rig.SubscribeRawAsync(bound, payload));

        code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
        (bound.State.Subscriptions + bound.Typed.Subscriptions).Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_fails_the_handler_gets_a_rate_limited_warning_and_the_next_update_arrives()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        rig.OnState = (request, _) => NumberOf(request) == 1
            ? throw new InvalidOperationException("secret detail")
            : Task.FromResult(new FeedDeliveryResponse(true));
        await rig.SubscribeAsync(bound);

        await bound.PublishStateAsync("0xabc", StateOf(1));
        await bound.PublishStateAsync("0xabc", StateOf(2));

        var arrived = await rig.StateArrivals.WaitForAsync(2);
        NumberOf(arrived[1]).Should().Be(2);
        var warnings = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Message.Should().Contain(PoolCallCodes.HandlerFailed).And.Contain(bound.Binding.SubjectId.ToString("N"));
    }

    [Fact]
    public async Task A_delivery_held_in_the_pool_is_cancelled_at_once_by_an_unsubscribe_and_a_new_subscription_delivers()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnState = async (request, cancellationToken) =>
        {
            if (NumberOf(request) != 1)
            {
                return new FeedDeliveryResponse(true);
            }

            entered.TrySetResult();
            try
            {
                await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return new FeedDeliveryResponse(true);
        };
        var first = await rig.SubscribeAsync(bound);
        await bound.PublishStateAsync("0xabc", StateOf(1));
        await entered.Task.WaitAsync(Guard);

        await rig.UnsubscribeAsync(bound, first);

        await cancelled.Task.WaitAsync(Guard);
        await rig.SubscribeAsync(bound);
        await bound.PublishStateAsync("0xabc", StateOf(2));
        var arrived = await rig.StateArrivals.WaitForAsync(2);
        NumberOf(arrived[1]).Should().Be(2);
    }

    [Fact]
    public async Task A_delivery_held_in_the_pool_is_cancelled_at_once_when_the_instance_is_unbound()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var other = rig.Bind();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnState = async (request, cancellationToken) =>
        {
            if (request.InstanceId != bound.Binding.SubjectId)
            {
                return new FeedDeliveryResponse(true);
            }

            entered.TrySetResult();
            try
            {
                await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return new FeedDeliveryResponse(true);
        };
        await rig.SubscribeAsync(bound);
        await bound.PublishStateAsync("0xabc", StateOf(1));
        await entered.Task.WaitAsync(Guard);

        rig.Bindings.Unbind(bound.Binding);

        await cancelled.Task.WaitAsync(Guard);
        await rig.SubscribeAsync(other);
        await other.PublishStateAsync("0xabc", StateOf(2));
        var arrived = await rig.StateArrivals.WaitForAsync(2);
        arrived[1].InstanceId.Should().Be(other.Binding.SubjectId);
    }

    [Fact]
    public async Task A_replica_that_is_lost_drops_the_update_without_a_call()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        rig.PoolIsLost();

        await bound.PublishStateAsync("0xabc", StateOf(1));
        await bound.PublishStateAsync("0xabc", StateOf(2));
        await rig.Lookups.WaitForAsync(2);

        rig.Calls.CountOf(FeedTargets.State).Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_feed_that_was_disposed_meanwhile_refuses_the_subscription_as_instance_unknown()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        bound.DisposeFeeds();

        var code = await CodeOfAsync(() => rig.SubscribeAsync(bound));

        code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Handles.Count<PooledFeedSubscription>(bound.Binding).Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData(FeedKind.State)]
    [InlineData(FeedKind.Typed)]
    public async Task A_subscription_ended_before_it_starts_never_subscribes_to_the_feed(FeedKind kind)
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscription = new PooledFeedSubscription(
            bound.Binding,
            Guid.NewGuid(),
            kind,
            bound.Binding.HostServices.TryGet<IDeviceReadAccess>()!,
            new PoolCalls(() => Substitute.For<IPoolReplicas>(), TestPoolLaunches.Child()),
            rig.Handles,
            rig.Clock,
            NullLogger.Instance);

        await subscription.DisposeAsync();
        await subscription.DisposeAsync();
        subscription.Start();

        (bound.State.Subscriptions + bound.Typed.Subscriptions).Should().Be(0);
    }

    [Fact]
    public async Task A_started_subscription_that_is_disposed_leaves_nothing_on_the_feed()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        var subscription = new PooledFeedSubscription(
            bound.Binding,
            Guid.NewGuid(),
            FeedKind.State,
            bound.Binding.HostServices.TryGet<IDeviceReadAccess>()!,
            new PoolCalls(() => Substitute.For<IPoolReplicas>(), TestPoolLaunches.Child()),
            rig.Handles,
            rig.Clock,
            NullLogger.Instance);

        subscription.Start();
        bound.State.Held.Should().Be(1);
        await subscription.DisposeAsync();

        bound.State.Held.Should().Be(0);
    }

    private sealed class Arrivals
    {
        private readonly SemaphoreSlim arrived = new(0);

        public void Add() => arrived.Release();

        public async Task WaitForAsync()
        {
            (await arrived.WaitAsync(Guard)).Should().BeTrue("the awaited handler step happens");
        }
    }
}

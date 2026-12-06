using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Feeds;

public sealed class PoolStateFeedsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static DeviceStateSnapshot StateSnapshot() =>
        new(Guid.NewGuid(), "source-1", "{\"secret\":\"confidential-state\"}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1))
        {
            CanonicalState = new Dictionary<string, string?> { ["power"] = "on" },
        };

    private static TypedDeviceSnapshot TypedSnapshot() =>
        new(Guid.NewGuid(), "source-1", "light", true, new Dictionary<string, System.Text.Json.JsonElement>(), DateTimeOffset.UnixEpoch);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture()
        {
            Feeds = new PoolStateFeeds(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Caller), Logs.CreateLogger("feeds"));
        }

        public Guid InstanceId { get; } = Guid.NewGuid();

        public ScriptedStorageCaller Caller { get; } = new();

        public RecordingLoggerFactory Logs { get; } = new();

        public PoolStateFeeds Feeds { get; }

        public Guid SubscriptionId(int index = 0) =>
            Caller.RequestsOf<FeedSubscribeRequest>(FeedTargets.Subscribe)[index].SubscriptionId;

        public Guid Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            Caller.Script(FeedTargets.Subscribe, new PoolEmpty());
            Feeds.State.Subscribe(handler);
            return SubscriptionId(Caller.RequestsOf<FeedSubscribeRequest>(FeedTargets.Subscribe).Count - 1);
        }

        public ValueTask DisposeAsync() => Feeds.DisposeAsync();
    }

    [Fact]
    public async Task Subscribing_tells_the_backend_before_it_returns()
    {
        await using var fixture = new Fixture();

        var id = fixture.Subscribe((_, _) => Task.CompletedTask);

        fixture.Caller.Targets.Should().Equal(FeedTargets.Subscribe);
        fixture.Caller.RequestsOf<FeedSubscribeRequest>(FeedTargets.Subscribe).Should().ContainSingle()
            .Which.Should().Be(new FeedSubscribeRequest(fixture.InstanceId, id, FeedKind.State));
        id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task The_typed_feed_subscribes_with_the_typed_kind()
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolEmpty());

        fixture.Feeds.Typed.Subscribe((_, _) => Task.CompletedTask);

        fixture.Caller.RequestsOf<FeedSubscribeRequest>(FeedTargets.Subscribe).Should().ContainSingle().Which.Kind.Should().Be(FeedKind.Typed);
    }

    [Fact]
    public async Task Subscribing_the_same_handler_twice_delivers_once()
    {
        await using var fixture = new Fixture();
        var calls = 0;
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        };
        var id = fixture.Subscribe(handler);

        fixture.Feeds.State.Subscribe(handler);
        var known = await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);

        known.Should().BeTrue();
        calls.Should().Be(1);
        fixture.Caller.CountOf(FeedTargets.Subscribe).Should().Be(1);
    }

    [Fact]
    public async Task Two_threads_subscribing_the_same_handler_end_with_one_subscription_and_one_host_call()
    {
        await using var fixture = new Fixture();
        var held = new TaskCompletionSource<PoolEmpty>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Caller.Script(FeedTargets.Subscribe, held);
        var calls = 0;
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        };
        Task first;
        Task second;

        try
        {
            first = Task.Run(() => fixture.Feeds.State.Subscribe(handler));
            await fixture.Caller.WaitForCallAsync(FeedTargets.Subscribe);
            second = Task.Run(() => fixture.Feeds.State.Subscribe(handler));
        }
        finally
        {
            held.TrySetResult(new PoolEmpty());
        }

        await Task.WhenAll(first, second).WaitAsync(Guard);
        await fixture.Feeds.DeliverAsync(fixture.SubscriptionId(), StateSnapshot(), CancellationToken.None);

        fixture.Caller.CountOf(FeedTargets.Subscribe).Should().Be(1);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_subscribe_the_backend_refuses_throws_and_keeps_no_handler()
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolCallException(HostFaultCodes.FacadeNotGranted, "The facade is not granted."));
        var invoked = false;

        var failure = Assert.Throws<HostCallFailedException>(() => fixture.Feeds.State.Subscribe((_, _) =>
        {
            invoked = true;
            return Task.CompletedTask;
        }));

        failure.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        (await fixture.Feeds.DeliverAsync(fixture.SubscriptionId(), StateSnapshot(), CancellationToken.None)).Should().BeFalse();
        invoked.Should().BeFalse();
        fixture.Caller.CountOf(FeedTargets.Unsubscribe).Should().Be(0);
    }

    [Fact]
    public async Task A_subscribe_refused_by_the_handle_table_and_one_refused_by_the_subscription_table_look_alike_to_the_plugin()
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, HostLimitRefusal.Reached(HostLimitResources.Handles, 64));
        fixture.Caller.Script(FeedTargets.Subscribe, HostLimitRefusal.Reached(HostLimitResources.Subscriptions, 8));

        var byHandles = Assert.ThrowsAny<Exception>(() => fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask));
        var bySubscriptions = Assert.ThrowsAny<Exception>(() => fixture.Feeds.Typed.Subscribe((_, _) => Task.CompletedTask));

        byHandles.Should().BeAssignableTo<InvalidOperationException>();
        bySubscriptions.GetType().Should().Be(byHandles.GetType());
        byHandles.Message.Should().Contain(HostLimitResources.Handles).And.Contain("64");
        bySubscriptions.Message.Should().Contain(HostLimitResources.Subscriptions).And.Contain("8");
        byHandles.Should().NotBeAssignableTo<PoolCallException>();
    }

    [Fact]
    public async Task A_delivery_invokes_the_handler_with_the_snapshot_and_answers_known()
    {
        await using var fixture = new Fixture();
        DeviceStateSnapshot? received = null;
        var id = fixture.Subscribe((snapshot, _) =>
        {
            received = snapshot;
            return Task.CompletedTask;
        });
        var sent = StateSnapshot();

        var known = await fixture.Feeds.DeliverAsync(id, sent, CancellationToken.None);

        known.Should().BeTrue();
        received.Should().BeSameAs(sent);
    }

    [Fact]
    public async Task A_delivery_for_an_unknown_subscription_answers_not_known()
    {
        await using var fixture = new Fixture();

        (await fixture.Feeds.DeliverAsync(Guid.NewGuid(), StateSnapshot(), CancellationToken.None)).Should().BeFalse();
        (await fixture.Feeds.DeliverAsync(Guid.NewGuid(), TypedSnapshot(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_after_unsubscribe_invokes_nothing_and_ends_the_backend_subscription()
    {
        await using var fixture = new Fixture();
        var invoked = false;
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) =>
        {
            invoked = true;
            return Task.CompletedTask;
        };
        var id = fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());

        fixture.Feeds.State.Unsubscribe(handler);
        var known = await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await fixture.Caller.WaitForCallAsync(FeedTargets.Unsubscribe);

        known.Should().BeFalse();
        invoked.Should().BeFalse();
        fixture.Caller.RequestsOf<FeedUnsubscribeRequest>(FeedTargets.Unsubscribe).Should().ContainSingle()
            .Which.Should().Be(new FeedUnsubscribeRequest(fixture.InstanceId, id));
    }

    [Fact]
    public async Task Unsubscribing_a_handler_that_is_not_subscribed_does_nothing()
    {
        await using var fixture = new Fixture();

        fixture.Feeds.State.Unsubscribe((_, _) => Task.CompletedTask);
        fixture.Feeds.Typed.Unsubscribe((_, _) => Task.CompletedTask);

        fixture.Caller.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_unsubscribe_call_is_logged_at_debug_and_does_not_reach_the_plugin()
    {
        await using var fixture = new Fixture();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;
        fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolCallException(PluginCallCodes.InstanceUnknown, "gone"));

        fixture.Feeds.State.Unsubscribe(handler);

        await fixture.Logs.WaitForAsync(entry => entry.Level == LogLevel.Debug && entry.Exception is not null);
    }

    [Fact]
    public async Task Unsubscribing_cancels_the_token_of_a_running_handler()
    {
        await using var fixture = new Fixture();
        var entered = Signal();
        var cancelled = Signal();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
            }
        };
        var id = fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        fixture.Feeds.State.Unsubscribe(handler);

        await cancelled.Task.WaitAsync(Guard);
        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task The_call_of_a_delivery_being_cancelled_cancels_the_token_of_the_handler()
    {
        await using var fixture = new Fixture();
        var entered = Signal();
        var cancelled = Signal();
        var id = fixture.Subscribe(async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
            }
        });
        using var call = new CancellationTokenSource();
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), call.Token);
        await entered.Task.WaitAsync(Guard);

        await call.CancelAsync();

        await cancelled.Task.WaitAsync(Guard);
        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task A_handler_that_throws_is_logged_without_the_snapshot_and_the_delivery_is_still_known()
    {
        await using var fixture = new Fixture();
        var id = fixture.Subscribe((_, _) => throw new InvalidOperationException("handler broke"));

        var known = await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);

        known.Should().BeTrue();
        var warning = fixture.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Exception.Should().BeOfType<InvalidOperationException>();
        fixture.Logs.Entries.Should().OnlyContain(entry => !entry.Message.Contains("confidential-state"));
    }

    [Fact]
    public async Task A_handler_that_faults_asynchronously_is_logged_and_the_delivery_is_still_known()
    {
        await using var fixture = new Fixture();
        var id = fixture.Subscribe(async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("late");
        });

        (await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None)).Should().BeTrue();

        fixture.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_handler_cancelled_because_its_subscription_ended_is_not_logged_as_a_warning()
    {
        await using var fixture = new Fixture();
        var entered = Signal();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var id = fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        fixture.Feeds.State.Unsubscribe(handler);

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
        fixture.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_state_feed_and_the_typed_feed_keep_separate_subscriptions()
    {
        await using var fixture = new Fixture();
        var stateCalls = 0;
        var typedCalls = 0;
        var stateId = fixture.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref stateCalls);
            return Task.CompletedTask;
        });
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolEmpty());
        fixture.Feeds.Typed.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref typedCalls);
            return Task.CompletedTask;
        });
        var typedId = fixture.SubscriptionId(1);

        (await fixture.Feeds.DeliverAsync(stateId, TypedSnapshot(), CancellationToken.None)).Should().BeFalse();
        (await fixture.Feeds.DeliverAsync(typedId, StateSnapshot(), CancellationToken.None)).Should().BeFalse();
        (await fixture.Feeds.DeliverAsync(stateId, StateSnapshot(), CancellationToken.None)).Should().BeTrue();
        (await fixture.Feeds.DeliverAsync(typedId, TypedSnapshot(), CancellationToken.None)).Should().BeTrue();

        stateCalls.Should().Be(1);
        typedCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_delivery_arriving_while_the_subscribe_call_is_open_reaches_the_handler()
    {
        await using var fixture = new Fixture();
        var held = new TaskCompletionSource<PoolEmpty>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Caller.Script(FeedTargets.Subscribe, held);
        var invoked = Signal();
        Task subscribing;

        try
        {
            subscribing = Task.Run(() => fixture.Feeds.State.Subscribe((_, _) =>
            {
                invoked.TrySetResult();
                return Task.CompletedTask;
            }));
            await fixture.Caller.WaitForCallAsync(FeedTargets.Subscribe);

            (await Task.Run(() => fixture.Feeds.DeliverAsync(fixture.SubscriptionId(), StateSnapshot(), CancellationToken.None)).WaitAsync(Guard)).Should().BeTrue();
        }
        finally
        {
            held.TrySetResult(new PoolEmpty());
        }

        await subscribing.WaitAsync(Guard);
        invoked.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Unsubscribing_while_the_subscribe_call_is_open_leaves_nothing_in_the_pool_and_ends_the_backend_subscription_after_it()
    {
        await using var fixture = new Fixture();
        var held = new TaskCompletionSource<PoolEmpty>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Caller.Script(FeedTargets.Subscribe, held);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;
        Task subscribing;
        Guid id;

        try
        {
            subscribing = Task.Run(() => fixture.Feeds.State.Subscribe(handler));
            await fixture.Caller.WaitForCallAsync(FeedTargets.Subscribe);
            id = fixture.SubscriptionId();

            fixture.Feeds.State.Unsubscribe(handler);

            fixture.Caller.CountOf(FeedTargets.Unsubscribe).Should().Be(0);
            subscribing.IsCompleted.Should().BeFalse();
            (await Task.Run(() => fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None)).WaitAsync(Guard)).Should().BeFalse();
        }
        finally
        {
            held.TrySetResult(new PoolEmpty());
        }

        await subscribing.WaitAsync(Guard);
        await fixture.Caller.WaitForCallAsync(FeedTargets.Unsubscribe);
        fixture.Caller.Targets.Should().Equal(FeedTargets.Subscribe, FeedTargets.Unsubscribe);
        fixture.Caller.RequestsOf<FeedUnsubscribeRequest>(FeedTargets.Unsubscribe).Should().ContainSingle().Which.SubscriptionId.Should().Be(id);
    }

    [Fact]
    public async Task Unsubscribing_from_inside_the_handler_itself_works()
    {
        await using var fixture = new Fixture();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = null!;
        handler = (_, _) =>
        {
            fixture.Feeds.State.Unsubscribe(handler);
            return Task.CompletedTask;
        };
        var id = fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());

        (await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None).WaitAsync(Guard)).Should().BeTrue();

        (await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None)).Should().BeFalse();
        await fixture.Caller.WaitForCallAsync(FeedTargets.Unsubscribe);
    }

    [Fact]
    public async Task Disposing_cancels_running_handlers_and_calls_nothing()
    {
        var fixture = new Fixture();
        var entered = Signal();
        var cancelled = Signal();
        var id = fixture.Subscribe(async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
            }
        });
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        await fixture.Feeds.DisposeAsync();

        await cancelled.Task.WaitAsync(Guard);
        (await delivery.WaitAsync(Guard)).Should().BeTrue();
        fixture.Caller.Targets.Should().Equal(FeedTargets.Subscribe);
        (await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_handler_that_ignores_its_token_does_not_block_dispose()
    {
        var fixture = new Fixture();
        var entered = Signal();
        var gate = Signal();
        var id = fixture.Subscribe(async (_, _) =>
        {
            entered.TrySetResult();
            await gate.Task;
        });
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(Guard);

            await fixture.Feeds.DisposeAsync().AsTask().WaitAsync(Guard);

            delivery.IsCompleted.Should().BeFalse();
        }
        finally
        {
            gate.TrySetResult();
        }

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task After_dispose_subscribing_throws_and_unsubscribing_does_nothing()
    {
        var fixture = new Fixture();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;
        fixture.Subscribe(handler);
        await fixture.Feeds.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask));
        Assert.Throws<ObjectDisposedException>(() => fixture.Feeds.Typed.Subscribe((_, _) => Task.CompletedTask));
        fixture.Feeds.State.Unsubscribe(handler);

        fixture.Caller.Targets.Should().Equal(FeedTargets.Subscribe);
    }

    [Fact]
    public async Task Null_handlers_are_refused()
    {
        await using var fixture = new Fixture();

        Assert.Throws<ArgumentNullException>(() => fixture.Feeds.State.Subscribe(null!));
        Assert.Throws<ArgumentNullException>(() => fixture.Feeds.Typed.Unsubscribe(null!));
    }

    private sealed class BlockingCallback : IDisposable
    {
        private readonly ManualResetEventSlim gate = new();
        private readonly TaskCompletionSource started = Signal();
        private readonly TaskCompletionSource entered = Signal();

        public Task Started => started.Task;

        public Task Entered => entered.Task;

        public Func<DeviceStateSnapshot, CancellationToken, Task> Handler =>
            async (_, token) =>
            {
                token.Register(() =>
                {
                    started.TrySetResult();
                    gate.Wait(Guard + Guard);
                });
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                }
            };

        public void Release() => gate.Set();

        public void Dispose()
        {
            gate.Set();
            gate.Dispose();
        }
    }

    [Fact]
    public async Task Unsubscribing_never_runs_token_callbacks_on_the_caller()
    {
        await using var fixture = new Fixture();
        using var blocking = new BlockingCallback();
        var id = fixture.Subscribe(blocking.Handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await blocking.Entered.WaitAsync(Guard);

        try
        {
            await Task.Run(() => fixture.Feeds.State.Unsubscribe(blocking.Handler)).WaitAsync(Guard);
            await Task.Run(() => fixture.Feeds.State.Unsubscribe(blocking.Handler)).WaitAsync(Guard);
            await blocking.Started.WaitAsync(Guard);
        }
        finally
        {
            blocking.Release();
        }

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_never_runs_token_callbacks_on_the_caller()
    {
        var fixture = new Fixture();
        using var blocking = new BlockingCallback();
        var id = fixture.Subscribe(blocking.Handler);
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await blocking.Entered.WaitAsync(Guard);

        try
        {
            await Task.Run(() => fixture.Feeds.DisposeAsync().AsTask()).WaitAsync(Guard);
            await blocking.Started.WaitAsync(Guard);
        }
        finally
        {
            blocking.Release();
        }

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task The_cancellation_of_a_delivery_call_never_runs_token_callbacks_on_its_canceller()
    {
        await using var fixture = new Fixture();
        using var blocking = new BlockingCallback();
        var id = fixture.Subscribe(blocking.Handler);
        using var call = new CancellationTokenSource();
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), call.Token);
        await blocking.Entered.WaitAsync(Guard);

        try
        {
            await Task.Run(() => call.CancelAsync()).WaitAsync(Guard);
            await blocking.Started.WaitAsync(Guard);
        }
        finally
        {
            blocking.Release();
        }

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
    }

    [Fact]
    public async Task A_token_callback_that_throws_is_logged_at_warning_and_the_delivery_still_ends()
    {
        await using var fixture = new Fixture();
        var entered = Signal();
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = async (_, token) =>
        {
            token.Register(() => throw new InvalidOperationException("callback broke"));
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
            }
        };
        var id = fixture.Subscribe(handler);
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());
        var delivery = fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None);
        await entered.Task.WaitAsync(Guard);

        fixture.Feeds.State.Unsubscribe(handler);

        (await delivery.WaitAsync(Guard)).Should().BeTrue();
        await fixture.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Exception is InvalidOperationException { Message: "callback broke" });
    }

    [Fact]
    public async Task A_subscribe_that_fails_without_a_refusal_ends_the_possible_backend_subscription()
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolCallException(PoolCallCodes.DeadlineExceeded, "too slow"));
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolEmpty());

        Assert.Throws<TimeoutException>(() => fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask));

        await fixture.Caller.WaitForCallAsync(FeedTargets.Unsubscribe);
        fixture.Caller.RequestsOf<FeedUnsubscribeRequest>(FeedTargets.Unsubscribe).Should().ContainSingle()
            .Which.Should().Be(new FeedUnsubscribeRequest(fixture.InstanceId, fixture.SubscriptionId()));
    }

    [Fact]
    public async Task A_failing_best_effort_unsubscribe_after_a_failed_subscribe_is_logged_at_debug()
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolCallException(PoolCallCodes.DeadlineExceeded, "too slow"));
        fixture.Caller.Script(FeedTargets.Unsubscribe, new PoolCallException(PluginCallCodes.InstanceUnknown, "gone"));

        Assert.Throws<TimeoutException>(() => fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask));

        await fixture.Logs.WaitForAsync(entry => entry.Level == LogLevel.Debug && entry.Exception is not null);
    }

    [Theory]
    [InlineData(HostFaultCodes.LimitReached)]
    [InlineData(HostFaultCodes.ArgumentInvalid)]
    [InlineData(HostFaultCodes.FacadeNotGranted)]
    [InlineData(PluginCallCodes.InstanceUnknown)]
    public async Task A_subscribe_the_backend_refused_sends_no_unsubscribe(string code)
    {
        await using var fixture = new Fixture();
        fixture.Caller.Script(FeedTargets.Subscribe, new PoolCallException(code, "refused"));

        Assert.ThrowsAny<Exception>(() => fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask));

        fixture.Caller.Targets.Should().Equal(FeedTargets.Subscribe);
    }

    [Fact]
    public async Task A_handler_that_returns_no_task_counts_as_completed_and_logs_nothing()
    {
        await using var fixture = new Fixture();
        var id = fixture.Subscribe((_, _) => null!);

        (await fixture.Feeds.DeliverAsync(id, StateSnapshot(), CancellationToken.None)).Should().BeTrue();

        fixture.Logs.Entries.Should().BeEmpty();
    }
}

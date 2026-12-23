using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class AlertTests
{
    private const string Subscriber = "TwinAlertSubscriber";
    private const string Failing = "TwinFailingAlertSubscriber";
    private const string Panicking = "TwinPanickingAlertSubscriber";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly Guid Binding = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherBinding = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Subject = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherSubject = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly string Category = $"Plugin.{PluginSide.PluginTypeId}.{Subject:N}";

    [Fact]
    public async Task A_subscriber_asks_the_host_for_its_scope_while_it_starts_and_while_it_takes_an_alert()
    {
        var calls = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("ask", "delivered"));
            return side.Calls.Select(call => $"{call.Binding} {Audit(call).InstanceId} {Audit(call).EntityType} {Audit(call).Action}").ToArray();
        });

        calls.Should().Equal($"{Binding:N} {Subject} alert subscribed", $"{Binding:N} {Subject} alert delivered");
    }

    [Fact]
    public async Task An_unknown_subscriber_is_refused_by_name()
    {
        var failures = await BothAsync(async side =>
        {
            await side.OpenScopeAsync(Binding, Subject);
            return new[] { await FailureAsync(ActivateAsync(side, "NoSuchSubscriber")), await FailureAsync(DeliverAsync(side, Alert("ask"))) };
        });

        failures.Should().Equal(
            "subscriber_unknown: The plugin type exports no alert subscriber 'NoSuchSubscriber'.",
            "subscriber_unknown: The binding holds no activated subscriber.");
    }

    [Fact]
    public async Task A_plugin_that_declares_no_subscriber_offers_none()
    {
        await using var side = await PluginSide.NativeAsync();
        await side.OpenScopeAsync(Binding, Subject);

        var failure = await FailureAsync(ActivateAsync(side, Subscriber));

        failure.Should().StartWith("subscriber_unknown: ");
        side.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_activation_is_refused_and_the_first_subscriber_stays()
    {
        var (failure, actions) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            var refused = await FailureAsync(ActivateAsync(side, Subscriber));
            await DeliverAsync(side, Alert("ask", "still there"));
            return (refused, Actions(side));
        });

        failure.Should().Be("plugin_argument_invalid: The binding already holds a subscriber.");
        actions.Should().Equal("subscribed", "still there");
    }

    [Fact]
    public async Task A_closed_scope_takes_neither_an_activation_nor_an_alert()
    {
        var failures = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await side.CloseScopeAsync(Binding);
            return new[] { await FailureAsync(ActivateAsync(side, Subscriber)), await FailureAsync(DeliverAsync(side, Alert("ask"))) };
        });

        failures.Should().AllBe($"instance_unknown: The binding {Binding:N} is not open in this pool.");
    }

    [Fact]
    public async Task A_subscriber_that_does_not_start_is_not_kept()
    {
        var (failures, logs) = await BothAsync(async side =>
        {
            await side.OpenScopeAsync(Binding, Subject);
            var refused = new[]
            {
                await FailureAsync(ActivateAsync(side, Failing)),
                await FailureAsync(DeliverAsync(side, Alert("ask"))),
                await FailureAsync(ActivateAsync(side, Failing)),
            };
            await ActivateAsync(side, Subscriber);
            await side.CloseScopeAsync(Binding);
            return (refused, Logs(side));
        });

        failures.Should().Equal(
            "plugin_failed: InvalidOperationException: the subscriber does not start",
            "subscriber_unknown: The binding holds no activated subscriber.",
            "plugin_failed: InvalidOperationException: the subscriber does not start");
        logs.Should().Equal($"Information {Category}: failing", $"Information {Category}: failing", $"Information {Category}: unsubscribed");
    }

    [Fact]
    public async Task A_subscriber_that_breaks_while_it_starts_is_not_kept()
    {
        var (failed, actions) = await BothAsync(async side =>
        {
            await side.OpenScopeAsync(Binding, Subject);
            var failure = await FailureAsync(ActivateAsync(side, Panicking));
            await ActivateAsync(side, Subscriber);
            return (BrokeWith(failure, "the subscriber broke"), Actions(side));
        });

        failed.Should().BeTrue();
        actions.Should().Equal("subscribed");
    }

    [Theory]
    [InlineData(HostFaultCodes.InvalidOperation, "plugin_failed: InvalidOperationException: the host refuses")]
    [InlineData(HostFaultCodes.ArgumentInvalid, "plugin_argument_invalid: ArgumentException: the host refuses")]
    [InlineData(HostFaultCodes.NotSupported, "plugin_not_supported: the host refuses")]
    public async Task A_refusal_of_the_host_that_a_subscriber_lets_out_is_its_failure(string code, string expected)
    {
        var failures = await BothAsync(async side =>
        {
            var refusing = true;
            side.OnHostCall = _ => refusing ? Task.FromException(new PoolCallException(code, "the host refuses")) : Task.CompletedTask;
            await side.OpenScopeAsync(Binding, Subject);
            var starting = await FailureAsync(ActivateAsync(side, Subscriber));
            refusing = false;
            await ActivateAsync(side, Subscriber);
            refusing = true;
            return new[] { starting, await FailureAsync(DeliverAsync(side, Alert("ask"))) };
        });

        failures.Should().Equal(expected, expected);
    }

    [Fact]
    public async Task An_alert_arrives_member_by_member()
    {
        var alert = new RepairsIssueRaisedEvent(
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"),
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002"),
            "record",
            "Critical",
            "a \"quoted\" text\nwith \\ and\t\0, ünïcode and 🏠",
            "the hint",
            "the.flow",
            new DateTimeOffset(2026, 12, 2, 9, 15, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567));

        var members = await RecordedAsync(alert);

        members.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["issueId"] = "aaaaaaaa-0000-0000-0000-000000000001",
            ["pluginInstanceId"] = "aaaaaaaa-0000-0000-0000-000000000002",
            ["code"] = "record",
            ["severity"] = "Critical",
            ["message"] = alert.Message,
            ["fixHint"] = "the hint",
            ["repairFlowId"] = "the.flow",
            ["raisedAtUtc"] = "2026-12-02T09:15:00.1234567+02:00",
        });
    }

    [Fact]
    public async Task What_an_alert_lacks_arrives_as_null_and_what_is_empty_as_empty()
    {
        var members = await RecordedAsync(new RepairsIssueRaisedEvent(Guid.Empty, Guid.Empty, "record", "", "", null, null, DateTimeOffset.UnixEpoch));

        members.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["issueId"] = Guid.Empty.ToString(),
            ["pluginInstanceId"] = Guid.Empty.ToString(),
            ["code"] = "record",
            ["severity"] = "",
            ["message"] = "",
            ["fixHint"] = null,
            ["repairFlowId"] = null,
            ["raisedAtUtc"] = "1970-01-01T00:00:00+00:00",
        });
    }

    [Fact]
    public async Task The_calls_of_a_subscriber_reach_the_host_in_their_order_from_its_start_to_its_end()
    {
        var (actions, logs) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("steps"));
            await DeliverAsync(side, Alert("farewell", "gone", "say"));
            await side.CloseScopeAsync(Binding);
            return (Actions(side), Logs(side));
        });

        actions.Should().Equal("subscribed", "first", "second", "third", "gone");
        logs.Should().Equal($"Information {Category}: between", $"Information {Category}: unsubscribed");
    }

    [Fact]
    public async Task A_line_of_a_subscriber_keeps_its_level_and_gets_the_category_of_the_scope()
    {
        var logs = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("log"));
            return Logs(side);
        });

        logs.Should().Equal(
            $"Trace {Category}: level 0",
            $"Debug {Category}: level 1",
            $"Information {Category}: level 2",
            $"Warning {Category}: level 3",
            $"Error {Category}: level 4",
            $"Critical {Category}: level 5");
    }

    [Fact]
    public async Task A_line_below_the_level_of_the_scope_is_not_written()
    {
        var logs = await BothAsync(async side =>
        {
            await side.OpenScopeAsync(Binding, Subject, LogLevel.Error);
            await ActivateAsync(side, Subscriber);
            await DeliverAsync(side, Alert("log"));
            return Logs(side);
        });

        logs.Should().Equal($"Error {Category}: level 4", $"Critical {Category}: level 5");
    }

    [Theory]
    [InlineData("operation", "plugin_failed: InvalidOperationException: no paper")]
    [InlineData("argument", "plugin_argument_invalid: ArgumentException: no paper")]
    [InlineData("unsupported", "plugin_not_supported: no paper")]
    public async Task An_alert_that_fails_is_answered_with_its_failure_and_the_subscriber_stays(string kind, string expected)
    {
        var (failure, actions) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            var failed = await FailureAsync(DeliverAsync(side, Alert("fail", "no paper", kind)));
            await DeliverAsync(side, Alert("ask", "after"));
            return (failed, Actions(side));
        });

        failure.Should().Be(expected);
        actions.Should().Equal("subscribed", "after");
    }

    [Fact]
    public async Task A_failure_of_the_plugin_s_own_is_named_by_its_code_where_dotnet_names_the_exception()
    {
        var (twin, native) = await EachAsync(async side =>
        {
            await ActivatedAsync(side);
            return await FailureAsync(DeliverAsync(side, Alert("fail", "no paper", "own")));
        });

        twin.Should().Be("plugin_failed: TwinAlertException: no paper");
        native.Should().Be("plugin_failed: OUT_OF_PAPER: no paper");
    }

    [Fact]
    public async Task A_panic_fails_only_its_own_alert()
    {
        var (failed, stillWaiting, actions) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            using var cancel = new CancellationTokenSource();
            var waiting = DeliverAsync(side, Alert("wait", "a"), cancel.Token);
            await LogAsync(side, "waiting: a");

            var failure = await FailureAsync(DeliverAsync(side, Alert("fail", "broken", "panic")));
            await DeliverAsync(side, Alert("ask", "after"));

            var kept = !waiting.IsCompleted;
            await cancel.CancelAsync();
            await CancelledAsync(waiting);
            return (BrokeWith(failure, "broken"), kept, Actions(side));
        });

        failed.Should().BeTrue();
        stillWaiting.Should().BeTrue();
        actions.Should().Equal("subscribed", "after");
    }

    [Fact]
    public async Task A_hundred_alerts_are_taken_at_once()
    {
        var cancelled = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            using var cancel = new CancellationTokenSource();
            var names = Enumerable.Range(0, 100).Select(number => $"{number:00}").ToArray();
            var waiting = names.Select(name => DeliverAsync(side, Alert("wait", name), cancel.Token)).ToArray();
            await Task.WhenAll(names.Select(name => LogAsync(side, $"waiting: {name}")));

            await cancel.CancelAsync();
            await Task.WhenAll(waiting.Select(CancelledAsync));
            await Task.WhenAll(names.Select(name => LogAsync(side, $"cancelled: {name}")));
            return Logs(side).Count(line => line.Contains("cancelled: ", StringComparison.Ordinal));
        });

        cancelled.Should().Be(100);
    }

    [Fact]
    public async Task A_cancelled_delivery_turns_only_its_own_host()
    {
        var (stillWaiting, logs) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            var given = DeliverAsync(side, Alert("wait", "first"), first.Token);
            await LogAsync(side, "waiting: first");
            var kept = DeliverAsync(side, Alert("wait", "second"), second.Token);
            await LogAsync(side, "waiting: second");

            await first.CancelAsync();
            await CancelledAsync(given);
            await LogAsync(side, "cancelled: first");
            await DeliverAsync(side, Alert("ask"));
            var waiting = !kept.IsCompleted;

            await second.CancelAsync();
            await CancelledAsync(kept);
            await LogAsync(side, "cancelled: second");
            return (waiting, Logs(side));
        });

        stillWaiting.Should().BeTrue();
        logs.Should().Equal(
            $"Information {Category}: waiting: first",
            $"Information {Category}: waiting: second",
            $"Information {Category}: cancelled: first",
            $"Information {Category}: cancelled: second");
    }

    [Fact]
    public async Task A_host_call_ends_with_the_delivery_it_belongs_to()
    {
        var actions = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            var held = new HeldCalls(side, "asked");
            using var cancel = new CancellationTokenSource();
            var delivery = DeliverAsync(side, Alert("ask", "asked"), cancel.Token);
            await held.EnteredAsync(1);

            await cancel.CancelAsync();
            await CancelledAsync(delivery);
            await LogAsync(side, "given up: asked");
            held.Release();
            return Actions(side);
        });

        actions.Should().Equal("subscribed", "asked");
    }

    [Fact]
    public async Task A_delivery_past_its_deadline_is_answered_and_turns_its_host()
    {
        var failure = await BothAsync(async side =>
        {
            var deadline = TimeSpan.FromSeconds(5);
            await ActivatedAsync(side);
            var delivery = DeliverAsync(side, Alert("wait", "a"), deadline: deadline);
            await LogAsync(side, "waiting: a");

            side.CallTime.Advance(deadline);

            var failed = await FailureAsync(delivery);
            await LogAsync(side, "cancelled: a");
            return failed;
        });

        failure.Should().StartWith($"{PoolCallCodes.DeadlineExceeded}: ");
    }

    [Fact]
    public async Task A_subscriber_ends_once_with_its_scope()
    {
        var logs = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await side.CloseScopeAsync(Binding);
            await side.CloseScopeAsync(Binding);
            return Logs(side);
        });

        logs.Should().Equal($"Information {Category}: unsubscribed");
    }

    [Theory]
    [InlineData("operation", "InvalidOperationException: no goodbye")]
    [InlineData("argument", "ArgumentException: no goodbye")]
    [InlineData("unsupported", "NotSupportedException: no goodbye")]
    public async Task A_subscriber_that_fails_to_end_is_logged_and_the_scope_closes(string kind, string expected)
    {
        var (logs, failure) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("farewell", "no goodbye", kind));
            await side.CloseScopeAsync(Binding);
            return (Logs(side), await FailureAsync(DeliverAsync(side, Alert("ask"))));
        });

        logs.Should().Equal(
            $"Information {Category}: unsubscribed",
            $"Warning Reeve.PluginHost.Types.PoolTypeHost: Disposing an object owned by the scope {Binding} failed. <- {expected}");
        failure.Should().StartWith("instance_unknown: ");
    }

    [Fact]
    public async Task A_subscriber_that_breaks_while_it_ends_is_logged_and_the_scope_closes()
    {
        var logs = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("farewell", "broken", "panic"));
            await side.CloseScopeAsync(Binding);
            return side.Logs.Entries.Where(entry => entry.Exception is not null)
                .Select(entry => (entry.Level, entry.Message, entry.Exception!.Message.EndsWith("broken", StringComparison.Ordinal))).ToArray();
        });

        logs.Should().Equal((LogLevel.Warning, $"Disposing an object owned by the scope {Binding} failed.", true));
    }

    [Fact]
    public async Task A_subscriber_that_does_not_end_does_not_keep_the_close_from_its_deadline()
    {
        var failure = await BothAsync(async side =>
        {
            var deadline = TimeSpan.FromSeconds(2);
            await ActivatedAsync(side);
            await DeliverAsync(side, Alert("farewell", "gone", "say"));
            var held = new HeldCalls(side, "gone");
            var closing = side.CloseScopeAsync(Binding, deadline);
            await held.EnteredAsync(1);

            side.CallTime.Advance(deadline);

            var failed = await FailureAsync(closing);
            held.Release();
            return failed;
        });

        failure.Should().StartWith($"{PoolCallCodes.DeadlineExceeded}: ");
    }

    [Fact]
    public async Task A_scope_waits_for_a_running_delivery_only_so_long_before_it_ends_the_subscriber()
    {
        var (stillWaiting, logs) = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            using var cancel = new CancellationTokenSource();
            var delivery = DeliverAsync(side, Alert("wait", "a"), cancel.Token);
            await LogAsync(side, "waiting: a");
            await CloseOverRunningCallsAsync(side);
            var waiting = !delivery.IsCompleted;

            await cancel.CancelAsync();
            await CancelledAsync(delivery);
            await LogAsync(side, "cancelled: a");
            return (waiting, Logs(side));
        });

        stillWaiting.Should().BeTrue();
        logs.Should().Equal(
            $"Information {Category}: waiting: a",
            $"Warning Reeve.PluginHost.Types.PoolTypeHost: The scope {Binding} still had calls running after {PoolDeadlines.ScopeCloseWait}; its host services are closed.",
            $"Information {Category}: unsubscribed",
            $"Information {Category}: cancelled: a");
    }

    [Fact]
    public async Task A_subscriber_that_starts_after_its_scope_closed_is_ended_again()
    {
        var (failure, logs) = await BothAsync(async side =>
        {
            await side.OpenScopeAsync(Binding, Subject);
            var held = new HeldCalls(side, "subscribed");
            var activation = ActivateAsync(side, Subscriber);
            await held.EnteredAsync(1);
            await CloseOverRunningCallsAsync(side);

            held.Release();

            return (await FailureAsync(activation), Logs(side));
        });

        failure.Should().Be("instance_unknown: The binding closed while its subscriber was activated.");
        logs.Should().HaveCount(2);
        logs[^1].Should().Be($"Information {Category}: unsubscribed");
    }

    [Fact]
    public async Task Many_subscribers_start_at_once()
    {
        const int count = 16;
        var started = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            var held = new HeldCalls(side, "subscribed");
            var bindings = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            foreach (var binding in bindings)
            {
                await side.OpenScopeAsync(binding, Subject);
            }

            var activations = bindings.Select(binding => ActivateAsync(side, Subscriber, binding)).ToArray();
            await held.EnteredAsync(count);
            held.Release();
            await Task.WhenAll(activations).WaitAsync(HangGuard);
            return activations.Length;
        });

        started.Should().Be(count);
    }

    [Fact]
    public async Task An_alert_is_taken_for_the_scope_it_came_through()
    {
        var calls = await BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await side.OpenScopeAsync(OtherBinding, OtherSubject);
            await ActivateAsync(side, Subscriber, OtherBinding);
            await DeliverAsync(side, Alert("ask", "one"));
            await DeliverAsync(side, Alert("ask", "two"), bindingId: OtherBinding);
            return side.Calls.Skip(2).Select(call => $"{Audit(call).InstanceId} {Audit(call).Action}").ToArray();
        });

        calls.Should().Equal($"{Subject} one", $"{OtherSubject} two");
    }

    [Fact]
    public async Task The_host_of_a_delivery_is_gone_once_it_is_answered()
    {
        await using var side = await NativeAsync();
        await ActivatedAsync(side);
        await DeliverAsync(side, Alert("keep"));

        await DeliverAsync(side, Alert("use_kept", "too late"));

        Actions(side).Should().Equal("subscribed", "INVALID_STATE");
    }

    private static async Task<T> BothAsync<T>(Func<PluginSide, Task<T>> scenario)
    {
        var (twin, native) = await EachAsync(scenario);
        native.Should().BeEquivalentTo(twin, options => options.WithStrictOrdering(), "a native plugin behaves as the .NET one");
        return twin;
    }

    private static async Task<(T Twin, T Native)> EachAsync<T>(Func<PluginSide, Task<T>> scenario)
    {
        await using var twin = await PluginSide.TwinAsync();
        await using var native = await NativeAsync();
        return (await scenario(twin), await scenario(native));
    }

    private static Task<PluginSide> NativeAsync() => PluginSide.NativeAsync(Subscriber, Failing, Panicking);

    private static Task<Dictionary<string, string?>> RecordedAsync(RepairsIssueRaisedEvent alert) =>
        BothAsync(async side =>
        {
            await ActivatedAsync(side);
            await DeliverAsync(side, alert);
            return Audit(side.Calls[^1]).Metadata!.Value.EnumerateObject().ToDictionary(member => member.Name, member => member.Value.GetString());
        });

    private static async Task ActivatedAsync(PluginSide side)
    {
        await side.OpenScopeAsync(Binding, Subject);
        await ActivateAsync(side, Subscriber);
    }

    private static Task ActivateAsync(PluginSide side, string subscriber, Guid? bindingId = null) =>
        side.CallAsync(
            AlertTargets.Activate,
            new AlertActivateRequest(subscriber),
            PoolPluginJson.Default.AlertActivateRequest,
            PoolProtocolJson.Default.PoolEmpty,
            bindingId ?? Binding);

    private static Task DeliverAsync(PluginSide side, RepairsIssueRaisedEvent alert, CancellationToken cancellationToken = default, TimeSpan? deadline = null, Guid? bindingId = null) =>
        side.CallAsync(
            AlertTargets.Deliver,
            new AlertDeliveryRequest(alert),
            PoolPluginJson.Default.AlertDeliveryRequest,
            PoolProtocolJson.Default.PoolEmpty,
            bindingId ?? Binding,
            deadline,
            cancellationToken);

    private static async Task CloseOverRunningCallsAsync(PluginSide side)
    {
        var closing = side.CloseScopeAsync(Binding);
        await side.Time.WhenTimerCreated(PoolDeadlines.ScopeCloseWait).WaitAsync(HangGuard);
        side.Time.Advance(PoolDeadlines.ScopeCloseWait);
        await closing.WaitAsync(HangGuard);
    }

    private static RepairsIssueRaisedEvent Alert(string code, string message = "message", string severity = "Warning") =>
        new(Guid.Empty, Guid.Empty, code, severity, message, null, null, DateTimeOffset.UnixEpoch);

    private static async Task<string> FailureAsync(Task call)
    {
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => call.WaitAsync(HangGuard));
        return $"{failure.Code}: {failure.Message}{string.Concat(failure.Data.Select(entry => $" [{entry.Key}={entry.Value}]"))}";
    }

    private static bool BrokeWith(string failure, string message) =>
        failure.StartsWith($"{PluginCallCodes.PluginFailed}: ", StringComparison.Ordinal) && failure.EndsWith($": {message}", StringComparison.Ordinal);

    private static Task CancelledAsync(Task call) =>
        Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(HangGuard));

    private static Task LogAsync(PluginSide side, string message) =>
        side.Logs.WaitForAsync(entry => entry.Message == message);

    private static string[] Logs(PluginSide side) =>
        side.Logs.Entries
            .Select(entry => $"{entry.Level} {entry.Category}: {entry.Message}{(entry.Exception is { } exception ? $" <- {exception.GetType().Name}: {exception.Message}" : "")}")
            .ToArray();

    private static string[] Actions(PluginSide side) => side.Calls.Select(call => Audit(call).Action).ToArray();

    private static AuditRequest Audit(HostCall call) => call.Request.Deserialize(PoolPluginJson.Default.AuditRequest)!;

    private sealed class HeldCalls
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim entered = new(0);

        public HeldCalls(PluginSide side, string action) =>
            side.OnHostCall = async call =>
            {
                if (Audit(call).Action == action)
                {
                    entered.Release();
                    await released.Task;
                }
            };

        public async Task EnteredAsync(int count)
        {
            for (var call = 0; call < count; call++)
            {
                (await entered.WaitAsync(HangGuard)).Should().BeTrue("the plugin asks the host");
            }
        }

        public void Release() => released.TrySetResult();
    }
}

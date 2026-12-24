using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class AlertTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Subscriber = "NativePluginTwin.TwinAlertSubscriber";
    private const string Failing = "NativePluginTwin.TwinFailingAlertSubscriber";
    private const string Panicking = "NativePluginTwin.TwinPanickingAlertSubscriber";

    private static readonly Guid Successor = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_subscriber_asks_the_host_for_its_scope_while_it_starts_and_while_it_takes_an_alert() =>
        LogsOf(await SameAsync(async plugin =>
        {
            plugin.Permissions = [PluginPermissions.DevicesRead];
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("ask", "delivered 🏠"));
            await plugin.CloseScopeAsync();
        })).Should().Equal(
            $"log Information subscribed with {PluginPermissions.DevicesRead}",
            $"log Information delivered 🏠 with {PluginPermissions.DevicesRead}",
            "log Information unsubscribed");

    [Fact]
    public async Task The_calls_of_a_delivery_reach_the_host_in_their_order_and_for_its_scope() =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("audit", "first second third"));
        })).Where(line => line.StartsWith($"host {BaselineTargets.Audit}", StringComparison.Ordinal)).Should().SatisfyRespectively(
            line => line.Should().Contain("first").And.Contain(Side.ScopeId.ToString()),
            line => line.Should().Contain("second").And.Contain(Side.ScopeId.ToString()),
            line => line.Should().Contain("third").And.Contain(Side.ScopeId.ToString()));

    [Theory]
    [InlineData(HostFaultCodes.InvalidOperation, PluginCallCodes.PluginFailed)]
    [InlineData(HostFaultCodes.ArgumentInvalid, PluginCallCodes.PluginArgumentInvalid)]
    [InlineData(HostFaultCodes.NotSupported, PluginCallCodes.PluginNotSupported)]
    [InlineData(HostFaultCodes.PermissionDenied, PluginCallCodes.PluginFailed)]
    [InlineData(HostFaultCodes.HostFailed, PluginCallCodes.PluginFailed)]
    [InlineData(PoolCallCodes.DeadlineExceeded, PluginCallCodes.PluginFailed)]
    public async Task A_refusal_of_the_host_ends_the_delivery_and_is_its_failure(string fault, string code)
    {
        var lines = await SameAsync(async plugin =>
        {
            plugin.Host.Answer(BaselineTargets.Audit, _ => throw new PoolCallException(fault, "The host refuses.", new Dictionary<string, string> { [HostFaultData.Permission] = "audit" }));
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("audit", "first second"));
            await DeliverAsync(plugin, Alert("ask", "after"));
        });

        FailuresOf(lines).Should().ContainSingle().Which.Should().StartWith($"failure {AlertTargets.Deliver} {code}: ");
        lines.Should().ContainSingle(line => line.StartsWith($"host {BaselineTargets.Audit}", StringComparison.Ordinal));
        LogsOf(lines)[^1].Should().Contain("after");
    }

    [Fact]
    public async Task A_cancelled_delivery_gives_up_its_host_call() =>
        await SameAsync(async plugin =>
        {
            var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.Host.Answer(BaselineTargets.Audit, async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                givenUp.SetResult();
                throw new OperationCanceledException(token);
            });
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            using var cancel = new CancellationTokenSource();
            var delivery = DeliverAsync(plugin, Alert("audit", "first second"), cancel.Token);
            await plugin.WaitForAsync($"host {BaselineTargets.Audit}");

            await cancel.CancelAsync();

            await delivery.WaitAsync(HangGuard);
            await givenUp.Task.WaitAsync(HangGuard);
        });

    [Fact]
    public async Task A_subscriber_asks_the_host_after_its_delivery_is_answered()
    {
        var lines = await SameAsync(async plugin =>
        {
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.Host.Answer(BaselineTargets.Audit, async (_, token) =>
            {
                await delivered.Task.WaitAsync(token);
                return new { };
            });
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("later", "first second"));
            delivered.SetResult();
            await plugin.WaitForAsync("later is over");
        });

        lines.SkipWhile(line => !line.StartsWith($"answer {AlertTargets.Deliver}", StringComparison.Ordinal)).Should().Contain(line => line.Contains("second"));
    }

    [Fact]
    public async Task A_subscriber_learns_that_it_is_ended_and_can_still_ask_the_host() =>
        LogsOf(await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("watch"));
            await plugin.CloseScopeAsync();
        }))[1..].Should().Equal("log Information stopped watching", "log Information unsubscribed");

    [Fact]
    public async Task A_scope_that_is_closed_after_its_successor_opened_ends_only_its_own_subscription()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("farewell", "no goodbye", "operation"));
            await plugin.OpenScopeAsync(binding: Successor);
            await ActivateAsync(plugin, Subscriber, Successor);
            await plugin.CloseScopeAsync();
            await DeliverAsync(plugin, Alert("ask", "still there"), binding: Successor);
            await plugin.CloseScopeAsync(Successor);
        });

        FailuresOf(lines).Should().BeEmpty();
        LogsOf(lines).Where(line => !line.Contains("Disposing")).Should().HaveCount(5).And.Contain(line => line.Contains("still there"));
    }

    [Theory]
    [InlineData(Subscriber)]
    [InlineData(Failing)]
    public async Task The_host_of_a_subscription_that_ended_or_did_not_start_is_ended(string subscriber)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();
        await ActivateAsync(plugin, subscriber);
        await plugin.CloseScopeAsync();
        await plugin.OpenScopeAsync(binding: Successor);
        await ActivateAsync(plugin, Subscriber, Successor);

        await DeliverAsync(plugin, Alert("ended"), binding: Successor);

        FailuresOf(plugin.Lines)[^1].Should().StartWith($"failure {AlertTargets.Deliver}").And.Contain(NativeErrorCodes.InvalidState);
    }

    [Fact]
    public async Task An_unknown_subscriber_is_refused_by_name() =>
        FailuresOf(await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, "NoSuchSubscriber");
            await DeliverAsync(plugin, Alert("ask"));
        })).Should().Equal(
            $"failure {AlertTargets.Activate} {PluginCallCodes.SubscriberUnknown}: The plugin type exports no alert subscriber 'NoSuchSubscriber'. []",
            $"failure {AlertTargets.Deliver} {PluginCallCodes.SubscriberUnknown}: The binding holds no activated subscriber. []");

    [Fact]
    public async Task A_plugin_that_declares_no_subscriber_offers_none()
    {
        var declared = TwinSide.Description;
        await using var plugin = await StartNativeAsync(declared with { Parts = declared.Parts with { AlertSubscribers = [] } });
        await plugin.OpenScopeAsync();

        await ActivateAsync(plugin, Subscriber);

        FailuresOf(plugin.Lines).Should().ContainSingle().Which.Should().Contain(PluginCallCodes.SubscriberUnknown);
    }

    [Fact]
    public async Task A_second_activation_is_refused_and_the_first_subscriber_stays()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("ask", "still there"));
        });

        FailuresOf(lines).Should().Equal($"failure {AlertTargets.Activate} {PluginCallCodes.PluginArgumentInvalid}: The binding already holds a subscriber. []");
        LogsOf(lines).Should().HaveCount(2).And.Contain(line => line.Contains("still there"));
    }

    [Fact]
    public async Task A_closed_scope_ends_its_subscriber_once_and_takes_neither_an_activation_nor_an_alert()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await plugin.CloseScopeAsync();
            await plugin.CloseScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("ask"));
        });

        LogsOf(lines).Should().ContainSingle(line => line.EndsWith("unsubscribed"));
        FailuresOf(lines).Should().HaveCount(2).And.OnlyContain(line => line.Contains(PluginCallCodes.InstanceUnknown));
    }

    [Fact]
    public async Task A_subscriber_that_does_not_start_is_not_kept()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Failing);
            await DeliverAsync(plugin, Alert("ask"));
            await ActivateAsync(plugin, Failing);
            await ActivateAsync(plugin, Subscriber);
            await plugin.CloseScopeAsync();
        });

        FailuresOf(lines).Where(line => line.EndsWith("InvalidOperationException: the subscriber does not start []")).Should().HaveCount(2);
        LogsOf(lines).Should().HaveCount(4);
    }

    [Theory]
    [InlineData("a \"quoted\" text\nwith \\ and\t, ünïcode", "the hint", "the.flow")]
    [InlineData("", null, null)]
    public async Task An_alert_arrives_member_by_member(string message, string? hint, string? flow)
    {
        var alert = new RepairsIssueRaisedEvent(
            Guid.NewGuid(), Guid.NewGuid(), "record", "Critical", message, hint, flow, new DateTimeOffset(2024, 12, 2, 9, 15, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567));

        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, alert);
        });

        LogsOf(lines)[^1].Should().Contain(alert.IssueId.ToString()).And.Contain("2024-12-02T09:15:00.1234567+02:00").And.Contain(hint ?? "\"fixHint\":null");
    }

    [Theory]
    [InlineData("operation", PluginCallCodes.PluginFailed)]
    [InlineData("argument", PluginCallCodes.PluginArgumentInvalid)]
    [InlineData("unsupported", PluginCallCodes.PluginNotSupported)]
    public async Task An_alert_that_fails_is_answered_with_its_failure_and_the_subscriber_stays(string kind, string code)
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("fail", "no paper", kind));
            await DeliverAsync(plugin, Alert("ask", "after"));
        });

        FailuresOf(lines).Should().ContainSingle().Which.Should().StartWith($"failure {AlertTargets.Deliver} {code}: ").And.Contain("no paper");
        LogsOf(lines)[^1].Should().Contain("after");
    }

    [Fact]
    public async Task A_failure_of_the_plugins_own_is_named_by_its_code()
    {
        await using var plugin = await ActivatedAsync();

        await DeliverAsync(plugin, Alert("fail", "no paper", "own"));

        FailuresOf(plugin.Lines).Should().Equal($"failure {AlertTargets.Deliver} {PluginCallCodes.PluginFailed}: OUT_OF_PAPER: no paper []");
    }

    [Fact]
    public async Task A_panic_fails_only_the_call_it_happens_in()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();
        await ActivateAsync(plugin, Panicking);
        await ActivateAsync(plugin, Subscriber);
        using var cancel = new CancellationTokenSource();
        var waiting = DeliverAsync(plugin, Alert("wait", "a"), cancel.Token);
        await plugin.WaitForAsync("waiting: a");

        await DeliverAsync(plugin, Alert("fail", "broken", "panic"));
        await DeliverAsync(plugin, Alert("ask", "after"));

        waiting.IsCompleted.Should().BeFalse();
        await cancel.CancelAsync();
        await waiting.WaitAsync(HangGuard);
        FailuresOf(plugin.Lines).Should().Equal(
            $"failure {AlertTargets.Activate} {PluginCallCodes.PluginFailed}: PANIC: The plugin panicked. []",
            $"failure {AlertTargets.Deliver} {PluginCallCodes.PluginFailed}: PANIC: The plugin panicked. []");
        LogsOf(plugin.Lines)[^1].Should().Contain("after");
    }

    [Fact]
    public async Task A_cancelled_delivery_is_answered_at_once_and_the_subscriber_stays()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            using var cancel = new CancellationTokenSource();
            var waiting = DeliverAsync(plugin, Alert("wait", "a"), cancel.Token);
            await plugin.WaitForAsync("waiting: a");
            await cancel.CancelAsync();
            await waiting.WaitAsync(HangGuard);
            await DeliverAsync(plugin, Alert("ask", "after"));
        });

        lines.Should().Contain($"cancelled {AlertTargets.Deliver}");
        LogsOf(lines)[^1].Should().Contain("after");
    }

    [Fact]
    public async Task A_cancelled_delivery_tells_only_its_own_host()
    {
        await using var plugin = await ActivatedAsync();
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var given = DeliverAsync(plugin, Alert("wait", "told first"), first.Token);
        var kept = DeliverAsync(plugin, Alert("wait", "told second"), second.Token);
        await plugin.WaitForAsync("waiting: told first");
        await plugin.WaitForAsync("waiting: told second");

        await first.CancelAsync();
        await given.WaitAsync(HangGuard);
        await plugin.WaitForAsync("given up: told first");
        await DeliverAsync(plugin, Alert("ask"));

        kept.IsCompleted.Should().BeFalse();
        plugin.Lines.Should().NotContain(line => line.Contains("given up: told second"));
        await second.CancelAsync();
        await kept.WaitAsync(HangGuard);
        await plugin.WaitForAsync("given up: told second");
    }

    [Fact]
    public async Task A_hundred_alerts_are_taken_at_once()
    {
        await using var plugin = await ActivatedAsync();
        using var cancel = new CancellationTokenSource();
        var names = Enumerable.Range(0, 100).Select(number => $"told {number:00}").ToArray();
        var waiting = names.Select(name => DeliverAsync(plugin, Alert("wait", name), cancel.Token)).ToArray();
        await Task.WhenAll(names.Select(name => plugin.WaitForAsync($"waiting: {name}")));

        await cancel.CancelAsync();

        await Task.WhenAll(waiting).WaitAsync(HangGuard);
        await Task.WhenAll(names.Select(name => plugin.WaitForAsync($"given up: {name}")));
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("argument")]
    [InlineData("unsupported")]
    [InlineData("own")]
    [InlineData("panic")]
    public async Task A_subscriber_that_fails_to_end_is_logged_and_the_scope_closes(string kind)
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await ActivateAsync(plugin, Subscriber);
            await DeliverAsync(plugin, Alert("farewell", "no goodbye", kind));
            await plugin.CloseScopeAsync();
            plugin.Host.LibraryLog.Lines.Should().Contain(line => line.StartsWith($"log Warning Disposing an object owned by the scope {Side.BindingId} failed."));
            await DeliverAsync(plugin, Alert("ask"));
        });

        FailuresOf(lines).Should().ContainSingle().Which.Should().Contain(PluginCallCodes.InstanceUnknown);
    }

    private static string[] LogsOf(IReadOnlyList<string> lines) =>
        lines.Where(line => line.StartsWith("log ", StringComparison.Ordinal)).ToArray();

    private static string[] FailuresOf(IReadOnlyList<string> lines) =>
        lines.Where(line => line.StartsWith("failure ", StringComparison.Ordinal)).ToArray();

    private static RepairsIssueRaisedEvent Alert(string code, string message = "message", string severity = "Warning") =>
        new(Guid.Empty, Guid.Empty, code, severity, message, null, null, DateTimeOffset.UnixEpoch);

    private static Task ActivateAsync(Side plugin, string subscriber, Guid? binding = null) =>
        plugin.CallAsync(
            AlertTargets.Activate,
            new AlertActivateRequest(subscriber),
            PoolPluginJson.Default.AlertActivateRequest,
            PoolProtocolJson.Default.PoolEmpty,
            subject: Side.ScopeId,
            binding: binding);

    private static Task DeliverAsync(Side plugin, RepairsIssueRaisedEvent alert, CancellationToken cancellationToken = default, Guid? binding = null) =>
        plugin.CallAsync(
            AlertTargets.Deliver,
            new AlertDeliveryRequest(alert),
            PoolPluginJson.Default.AlertDeliveryRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken,
            Side.ScopeId,
            binding);

    private async Task<NativeSide> ActivatedAsync()
    {
        var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();
        await ActivateAsync(plugin, Subscriber);
        return plugin;
    }
}

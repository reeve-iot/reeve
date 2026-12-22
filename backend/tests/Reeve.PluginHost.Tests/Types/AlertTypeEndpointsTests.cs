using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Types.AlertRig;

namespace Reeve.PluginHost.Tests.Types;

public sealed class AlertTypeEndpointsTests
{
    [Fact]
    public async Task A_subscriber_is_activated_with_the_scope_s_host_services()
    {
        await using var rig = await PoolRig.StartAsync();
        var subject = Guid.NewGuid();
        var binding = await rig.OpenActivatedAsync(Behavior, subjectId: subject);

        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.Audit, "wired"));

        var audit = rig.Recorded<AuditRequest>().Should().ContainSingle().Which;
        audit.Action.Should().Be("subscriber.wired");
        audit.InstanceId.Should().Be(subject, "the subscriber's host services are the scope's");
    }

    [Fact]
    public async Task An_unknown_subscriber_class_answers_subscriber_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        var failure = await rig.ActivationFailureAsync(binding, "PluginForPool.NoSuchSubscriber");

        failure.Code.Should().Be(PluginCallCodes.SubscriberUnknown);
        failure.Message.Should().Contain("PluginForPool.NoSuchSubscriber");
    }

    [Fact]
    public async Task A_class_the_activator_cannot_construct_is_refused_naming_it()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        var failure = await rig.ActivationFailureAsync(binding, Needy);

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain(Needy).And.Contain(nameof(InvalidOperationException));
        var retry = await rig.ActivationFailureAsync(binding, Needy);
        retry.Code.Should().Be(PluginCallCodes.FactoryFailed, "a failed activation leaves the binding free to activate again");
    }

    [Fact]
    public async Task A_constructor_that_throws_is_answered_as_a_plugin_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        var failure = await rig.ActivationFailureAsync(binding, Throwing);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("constructor throws");
    }

    [Fact]
    public async Task A_constructor_that_throws_from_the_activator_s_own_assembly_is_answered_as_a_plugin_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        var failure = await rig.ActivationFailureAsync(binding, ActivatorThrowing);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task The_constructor_the_activator_s_attribute_marks_is_the_one_used()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Attributed);

        await rig.DeliverAsync(binding, Alert("any"));

        rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Action.Should().Be("constructor.host-services");
    }

    [Fact]
    public async Task A_second_activation_of_one_binding_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Behavior);

        var failure = await rig.ActivationFailureAsync(binding, Disposable);

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.Audit, "first"));
        rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Action.Should().Be("subscriber.first", "the first subscriber stays");
    }

    [Fact]
    public async Task An_alert_reaches_the_subscriber_member_by_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Behavior);
        var alert = new Reeve.PluginAbstractions.Alerts.RepairsIssueRaisedEvent(
            Guid.NewGuid(), Guid.NewGuid(), PoolSubscriberCodes.Echo, "Critical", "the message", "the hint", "the.flow", new DateTimeOffset(2026, 12, 2, 9, 15, 0, TimeSpan.Zero));

        await rig.DeliverAsync(binding, alert);

        var members = rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Metadata!.Value;
        members.GetProperty("IssueId").GetString().Should().Be(alert.IssueId.ToString());
        members.GetProperty("PluginInstanceId").GetString().Should().Be(alert.PluginInstanceId.ToString());
        members.GetProperty("Code").GetString().Should().Be(PoolSubscriberCodes.Echo);
        members.GetProperty("Severity").GetString().Should().Be("Critical");
        members.GetProperty("Message").GetString().Should().Be("the message");
        members.GetProperty("FixHint").GetString().Should().Be("the hint");
        members.GetProperty("RepairFlowId").GetString().Should().Be("the.flow");
        members.GetProperty("RaisedAtUtc").GetString().Should().Be("2026-12-02T09:15:00.0000000+00:00");
    }

    [Fact]
    public async Task A_delivery_without_an_activation_answers_subscriber_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        var failure = await rig.DeliveryFailureAsync(binding, Alert(PoolSubscriberCodes.Audit));

        failure.Code.Should().Be(PluginCallCodes.SubscriberUnknown);
    }

    [Fact]
    public async Task A_subscriber_that_throws_is_answered_as_a_plugin_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Behavior);

        var failure = await rig.DeliveryFailureAsync(binding, Alert(PoolSubscriberCodes.Throw));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("subscriber throws");
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.Audit, "after"));
        rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Action.Should().Be("subscriber.after", "a throw leaves the subscriber in place");
    }

    [Fact]
    public async Task A_cancelled_delivery_cancels_the_subscriber_s_token()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Behavior);
        using var cancel = new CancellationTokenSource();
        var delivery = rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.WaitForCancel, probe.Path), cancel.Token);
        try
        {
            await probe.WaitForLineAsync("entered");
        }
        finally
        {
            await cancel.CancelAsync();
        }

        await probe.WaitForLineAsync("cancelled");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guarded.For(delivery, "the cancelled delivery to end"));
    }

    [Fact]
    public async Task Work_a_subscriber_left_running_reaches_the_host_services_after_the_delivery_answered()
    {
        using var probe = new ProbeFile();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "late.gate");
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Behavior);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.AuditAfterReturn, gate));
        rig.Recorded<AuditRequest>().Should().BeEmpty();

        File.WriteAllText(gate, "released");

        await rig.WaitForAsync<AuditRequest>(1);
        rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Action.Should().Be("subscriber.late");
    }

    [Fact]
    public async Task A_line_the_subscriber_logs_reaches_the_pool_s_log_under_the_scope_s_category()
    {
        await using var rig = await PoolRig.StartAsync();
        var subject = Guid.NewGuid();
        var binding = await rig.OpenActivatedAsync(Behavior, subjectId: subject);

        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.Log, "hello"));

        await rig.WaitForLogAsync("typed-logger:hello");
        await rig.WaitForLogAsync("factory-logger:hello");
        rig.PluginLogs().Should().OnlyContain(entry => entry.Category.EndsWith(subject.ToString("N"), StringComparison.Ordinal), "every line goes through the scope's logger");
    }

    [Fact]
    public async Task A_disposable_subscriber_is_disposed_when_its_scope_closes()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Disposable);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.Disposable, probe.Path));
        probe.Lines().Should().Equal("delivered");

        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().Equal("delivered", "dispose");
    }

    [Fact]
    public async Task A_disposable_subscriber_ignores_an_alert_that_is_not_addressed_to_it()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(Disposable);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.WaitForCancel, probe.Path));

        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().BeEmpty();
    }

    [Fact]
    public async Task An_async_disposable_subscriber_ignores_an_alert_that_is_not_addressed_to_it()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(AsyncDisposable);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.WaitForCancel, probe.Path));

        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().BeEmpty();
    }

    [Fact]
    public async Task A_subscriber_whose_dispose_blocks_ignores_an_alert_that_is_not_addressed_to_it()
    {
        using var probe = new ProbeFile();
        await File.WriteAllTextAsync(probe.Path + ".gate", string.Empty);
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(BlockingDispose);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.WaitForCancel, probe.Path));

        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().BeEmpty();
    }

    [Fact]
    public async Task A_subscriber_whose_dispose_blocks_does_not_keep_the_close_handler_from_answering_its_cancellation()
    {
        using var probe = new ProbeFile();
        var gate = probe.Path + ".gate";
        var deadline = TimeSpan.FromSeconds(2);
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(BlockingDispose);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.BlockingDispose, probe.Path));
        try
        {
            var closing = rig.CloseScopeAsync(binding, deadline);
            await probe.WaitForLineAsync("dispose-entered");
            rig.Pair.TimeB.Advance(deadline);

            var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(closing, "the close handler to answer its deadline"));

            failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        }
        finally
        {
            File.WriteAllText(gate, "released");
        }
    }

    [Fact]
    public async Task A_blocked_close_frees_its_inbound_slot()
    {
        using var probe = new ProbeFile();
        var deadline = TimeSpan.FromSeconds(2);
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(BlockingDispose);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.BlockingDispose, probe.Path));
        var other = Guid.NewGuid();
        await rig.OpenScopeAsync(other);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parks = new List<Task>();
        try
        {
            var closing = rig.CloseScopeAsync(binding, deadline);
            await probe.WaitForLineAsync("dispose-entered");
            rig.Pair.TimeB.Advance(deadline);
            await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(closing, "the close handler to answer its deadline"));

            for (var call = 0; call < PoolCallLimits.MaxConcurrentInbound; call++)
            {
                parks.Add(rig.ParkAsync(other));
            }

            for (var call = 0; call < parks.Count; call++)
            {
                await Guarded.For(rig.TypeProbe.ParksEntered.WaitAsync(), "every further call to be admitted");
            }

            parks.Should().OnlyContain(park => !park.IsCompleted, "no further call is answered busy");
        }
        finally
        {
            parking.Release();
            File.WriteAllText(probe.Path + ".gate", "released");
        }

        await Guarded.For(Task.WhenAll(parks), "the further calls to end");
    }

    [Fact]
    public async Task A_subscriber_that_is_async_disposable_is_disposed_asynchronously_once_when_its_scope_closes()
    {
        using var probe = new ProbeFile();
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenActivatedAsync(AsyncDisposable);
        await rig.DeliverAsync(binding, Alert(PoolSubscriberCodes.AsyncDisposable, probe.Path));

        await rig.CloseScopeAsync(binding);

        probe.Lines().Should().Equal("delivered", "dispose-async");
    }

    [Fact]
    public async Task A_retired_context_is_collected_though_a_subscriber_was_activated_and_closed()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var old = await rig.OpenActivatedAsync(Behavior, "sha-old");
        await rig.DeliverAsync(old, Alert(PoolSubscriberCodes.Audit, "ran"));
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(newer, "sha-new");

        await rig.CloseScopeAsync(old);

        rig.Types.ContextCount.Should().Be(1);
        await Unloaded.WaitAsync(created[0], "the retired context of the subscriber scope");
    }

}

internal static class PoolSubscriberCodes
{
    public const string Audit = "audit";
    public const string Echo = "echo";
    public const string AuditAfterReturn = "audit-after-return";
    public const string Log = "log";
    public const string Throw = "throw";
    public const string WaitForCancel = "wait-for-cancel";
    public const string Disposable = "disposable";
    public const string BlockingDispose = "blocking-dispose";
    public const string AsyncDisposable = "async-disposable";
}

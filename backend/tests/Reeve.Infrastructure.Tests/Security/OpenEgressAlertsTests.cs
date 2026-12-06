using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class OpenEgressAlertsTests
{
    private static Reeve.Domain.Alerts.AlertFingerprint Denial(string host, int port = 443) =>
        EgressAlertFingerprint.TryCreate("core:webhook", null, host, port)!;

    private static OpenEgressAlerts.AlertKey Key(string host, int port = 443) =>
        OpenEgressAlerts.AlertKey.From(Denial(host, port).Parameters)!.Value;

    [Fact]
    public void An_allowed_call_queues_nothing_while_no_alert_is_open()
    {
        var open = new OpenEgressAlerts();

        open.CallAllowed("core:webhook", null, "a.example", 443);

        open.Clears.TryRead(out _).Should().BeFalse();
        open.Count.Should().Be(0);
    }

    [Fact]
    public void The_key_read_back_from_a_type_scopes_alert_is_the_key_its_allowed_call_clears()
    {
        var open = new OpenEgressAlerts();
        var denial = EgressAlertFingerprint.TryCreate(new BlockedEgressSignal(
            "a.example", 443, null, null, "PluginHostNotAllowlisted", "plugin", "acme.x", null, null, null))!;
        open.Replace([OpenEgressAlerts.AlertKey.From(denial.Parameters)!.Value], OpenEgressAlerts.BeginRefresh());

        open.CallAllowed(EgressAlertSubject.Of("plugin", "acme.y", null), null, "a.example", 443);
        var instance = Guid.NewGuid();
        open.CallAllowed(EgressAlertSubject.Of("plugin", "acme.x", instance), instance, "a.example", 443);
        open.Contains(denial).Should().BeTrue("another type and an instance are other subjects");

        open.CallAllowed(EgressAlertSubject.Of("plugin", "acme.x", null), null, "a.example", 443);

        open.Contains(denial).Should().BeFalse();
        open.Clears.TryRead(out var clear).Should().BeTrue();
        clear.Fingerprint.Should().Be(denial.Hash);
    }

    [Fact]
    public void A_refresh_drops_an_alert_the_table_no_longer_holds_and_keeps_one_it_does()
    {
        var open = new OpenEgressAlerts();
        open.MarkOpen(Denial("cleared.example"));
        open.MarkOpen(Denial("active.example"));

        open.Replace([Key("active.example"), Key("new.example")], OpenEgressAlerts.BeginRefresh());

        open.Contains(Denial("cleared.example")).Should().BeFalse();
        open.Contains(Denial("active.example")).Should().BeTrue();
        open.Contains(Denial("new.example")).Should().BeTrue();
        open.Count.Should().Be(2);
    }

    [Fact]
    public void An_alert_raised_after_a_refresh_began_survives_it_because_the_read_may_have_missed_it()
    {
        var open = new OpenEgressAlerts();
        var readStartedAt = OpenEgressAlerts.BeginRefresh();
        open.MarkOpen(Denial("raised-meanwhile.example"));

        open.Replace([], readStartedAt);

        open.Contains(Denial("raised-meanwhile.example")).Should().BeTrue();
    }

    [Fact]
    public void After_a_refresh_empties_the_set_a_success_does_no_further_work()
    {
        var open = new OpenEgressAlerts();
        open.MarkOpen(Denial("a.example"));
        open.Replace([], OpenEgressAlerts.BeginRefresh());

        open.CallAllowed("core:webhook", null, "a.example", 443);

        open.Count.Should().Be(0);
        open.Clears.TryRead(out _).Should().BeFalse("the alert is no longer open, so there is nothing to clear");
    }

    [Fact]
    public void A_clear_that_does_not_fit_in_the_full_queue_leaves_the_alert_open_for_the_next_success()
    {
        var open = new OpenEgressAlerts();
        const int capacity = 1024;
        for (var i = 0; i <= capacity; i++) open.MarkOpen(Denial($"h{i}.example"));
        for (var i = 0; i < capacity; i++) open.CallAllowed("core:webhook", null, $"h{i}.example", 443);

        open.CallAllowed("core:webhook", null, $"h{capacity}.example", 443);

        open.Contains(Denial($"h{capacity}.example")).Should().BeTrue("its clear was not queued");
        open.Clears.TryRead(out _).Should().BeTrue();
        open.CallAllowed("core:webhook", null, $"h{capacity}.example", 443);
        open.Contains(Denial($"h{capacity}.example")).Should().BeFalse("with room in the queue the next success queues it");
    }

    [Fact]
    public void A_queued_clear_carries_the_time_of_the_allowed_call()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var open = new OpenEgressAlerts(time);
        open.MarkOpen(Denial("a.example"));

        open.CallAllowed("core:webhook", null, "a.example", 443);
        time.Advance(TimeSpan.FromMinutes(1));

        open.Clears.TryRead(out var clear).Should().BeTrue();
        clear.RequestedAt.Should().Be(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
    }
}

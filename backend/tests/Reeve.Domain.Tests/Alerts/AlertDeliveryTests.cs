using AwesomeAssertions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Alerts;

public sealed class AlertDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();
    private const string Condition = "plugin.issue";
    private const string Event = "workflow.scripting_switched_off";

    [Fact]
    public void First_raise_at_threshold_is_delivered() =>
        Candidate(null, Raise(null, IssueSeverity.Error), null).Should().Be(IssueSeverity.Error);

    [Theory]
    [InlineData(AlertState.Open, 3, IssueSeverity.Error, 3, IssueSeverity.Error, true)]
    [InlineData(AlertState.Open, 3, IssueSeverity.Warning, 3, IssueSeverity.Warning, false)]
    [InlineData(AlertState.Open, 3, IssueSeverity.Error, 2, IssueSeverity.Error, false)]
    [InlineData(AlertState.Resolved, 3, IssueSeverity.Error, 3, IssueSeverity.Error, false)]
    [InlineData(AlertState.Open, 3, IssueSeverity.Info, 3, IssueSeverity.Error, false)]
    public void An_alert_continuing_an_open_alert_is_delivered_only_above_what_that_alert_still_stands_for(
        AlertState continuedState, int continuedOccurrence, IssueSeverity continuedSeverity, int deliveredOccurrence,
        IssueSeverity deliveredSeverity, bool silent)
    {
        var after = Raise(null, IssueSeverity.Error);
        var continued = new ContinuedAlert(continuedState, continuedOccurrence, continuedSeverity,
            new AlertDeliveryMark(deliveredOccurrence, deliveredSeverity));

        var mark = AlertDelivery.Continuing(after, null, [continued]);

        (Candidate(null, after, mark) is null).Should().Be(silent);
    }

    [Fact]
    public void An_alert_continuing_nothing_delivered_keeps_its_own_mark() =>
        AlertDelivery.Continuing(Raise(null, IssueSeverity.Error), null, [new ContinuedAlert(AlertState.Open, 1, IssueSeverity.Error, null)]).Should().BeNull();

    [Fact]
    public void Poll_reraise_is_not_delivered() {
        var before = Raise(null, IssueSeverity.Error);
        Candidate(before, Raise(before, IssueSeverity.Error), new AlertDeliveryMark(before.Occurrence, before.Severity))
            .Should().BeNull();
    }

    [Fact]
    public void Event_repeat_while_open_is_not_delivered() {
        var before = Raise(null, IssueSeverity.Warning, Event);
        var after = Raise(before, IssueSeverity.Warning, Event);
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, before.Severity)).Should().BeNull();
    }

    [Fact]
    public void Error_warning_error_does_not_repeat_a_delivered_error() {
        var error = Raise(null, IssueSeverity.Error);
        var warning = Raise(error, IssueSeverity.Warning);
        var after = Raise(warning, IssueSeverity.Error);
        Candidate(warning, after, new AlertDeliveryMark(error.Occurrence, error.Severity)).Should().BeNull();
    }

    [Fact]
    public void Error_escalation_to_critical_is_delivered() {
        var before = Raise(null, IssueSeverity.Error);
        var after = Raise(before, IssueSeverity.Critical);
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, before.Severity)).Should().Be(IssueSeverity.Critical);
    }

    [Fact]
    public void Warning_to_error_with_error_threshold_is_delivered() {
        var before = Raise(null, IssueSeverity.Warning);
        var after = Raise(before, IssueSeverity.Error);
        AlertDelivery.Admits(IssueSeverity.Error, 1, after.Severity).Should().BeTrue();
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, before.Severity)).Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public void Raise_after_clear_is_delivered_as_a_new_occurrence() {
        var before = AlertTransition.Clear(Raise(null, IssueSeverity.Error), Now.AddMinutes(1));
        var after = Raise(before, IssueSeverity.Error, at: Now.AddMinutes(2));
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, IssueSeverity.Error)).Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public void Warning_silence_does_not_cover_error() {
        var before = Raise(null, IssueSeverity.Warning);
        var suppression = Suppression(before, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var after = Raise(before, IssueSeverity.Error, suppressions: [suppression]);
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, before.Severity), [suppression]).Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public void Critical_silence_covers_error() {
        var before = Raise(null, IssueSeverity.Warning);
        var suppression = Suppression(before, AlertSuppressionMode.Silenced, IssueSeverity.Critical, null);
        var after = Raise(before, IssueSeverity.Error, suppressions: [suppression]);
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, before.Severity), [suppression]).Should().BeNull();
    }

    [Fact]
    public void Raise_while_snoozed_is_not_delivered() {
        var before = Raise(null, IssueSeverity.Warning);
        var suppression = Suppression(before, AlertSuppressionMode.Snoozed, IssueSeverity.Critical, Now.AddHours(1));
        var after = Raise(before, IssueSeverity.Error, suppressions: [suppression]);
        Candidate(before, after, null, [suppression]).Should().BeNull();
    }

    [Fact]
    public void Acknowledged_error_escalating_to_critical_is_delivered() {
        var before = AlertTransition.Acknowledge(Raise(null, IssueSeverity.Error), User, Now);
        var after = Raise(before, IssueSeverity.Critical);
        Candidate(before, after, new AlertDeliveryMark(before.Occurrence, IssueSeverity.Error)).Should().Be(IssueSeverity.Critical);
    }

    [Fact]
    public void No_selected_sinks_does_not_admit_delivery() =>
        AlertDelivery.Admits(IssueSeverity.Error, 0, IssueSeverity.Critical).Should().BeFalse();

    [Fact]
    public void Severity_below_threshold_is_not_admitted() =>
        AlertDelivery.Admits(IssueSeverity.Error, 1, IssueSeverity.Warning).Should().BeFalse();

    [Fact]
    public void Expired_snooze_does_not_suppress() {
        var alert = Raise(null, IssueSeverity.Error);
        var expired = Suppression(alert, AlertSuppressionMode.Snoozed, IssueSeverity.Critical, Now);
        AlertDelivery.SuppressedAt(alert.Severity, [expired], Now).Should().BeFalse();
    }

    [Fact]
    public void A_poll_after_a_held_back_raise_does_not_backfill_when_the_snooze_has_lifted() {
        var held = Raise(null, IssueSeverity.Error);
        var snooze = Suppression(held, AlertSuppressionMode.Snoozed, IssueSeverity.Critical, Now);
        var poll = Raise(held, IssueSeverity.Error, at: Now.AddMinutes(1));
        Candidate(held, poll, null, [snooze]).Should().BeNull();
    }

    [Fact]
    public void A_standing_alert_is_not_delivered_when_the_threshold_is_lowered_to_it() {
        var standing = Raise(null, IssueSeverity.Warning);
        var poll = Raise(standing, IssueSeverity.Warning, at: Now.AddMinutes(1));
        AlertDelivery.Admits(IssueSeverity.Warning, 1, poll.Severity).Should().BeTrue();
        Candidate(standing, poll, null).Should().BeNull();
    }

    [Fact]
    public void A_standing_alert_is_not_delivered_when_delivery_is_turned_on_at_the_next_poll() {
        var standing = Raise(null, IssueSeverity.Critical);
        var poll = Raise(standing, IssueSeverity.Critical, at: Now.AddMinutes(1));
        Candidate(standing, poll, null).Should().BeNull();
    }

    private static IssueSeverity? Candidate(AlertRecord? before, AlertRecord after, AlertDeliveryMark? mark,
        IReadOnlyCollection<AlertSuppression>? suppressions = null) =>
        AlertDelivery.Candidate(before, after, mark, suppressions ?? [], Now);

    private static AlertRecord Raise(AlertRecord? before, IssueSeverity severity, string kind = Condition,
        DateTimeOffset? at = null, IReadOnlyCollection<AlertSuppression>? suppressions = null)
    {
        var definition = AlertKindCatalog.All[kind];
        var parameters = before is not null
            ? before.Parameters.ToDictionary(pair => pair.Key, pair => (string?)pair.Value)
            : kind == Condition
                ? new Dictionary<string, string?> { ["pluginInstanceId"] = Guid.NewGuid().ToString(), ["code"] = "test" }
                : new Dictionary<string, string?> { ["workflowId"] = Guid.Empty.ToString() };
        var fingerprint = AlertFingerprint.Create(definition, parameters);
        return AlertTransition.Raise(definition, fingerprint, before, Guid.NewGuid(), severity,
            new AlertPayload("message", null, null, null, null), 1, at ?? Now, suppressions ?? []);
    }

    private static AlertSuppression Suppression(AlertRecord alert, AlertSuppressionMode mode,
        IssueSeverity severity, DateTimeOffset? until) =>
        new(alert.Fingerprint, mode, severity, until, User, Now, null, null);
}

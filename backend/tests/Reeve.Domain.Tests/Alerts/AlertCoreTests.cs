using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Alerts;

public sealed partial class AlertCoreTests
{
    private const string Cond = "workload.diagnostic";
    private const string WarnEvent = "workflow.scripting_switched_off";
    private const string AutomationDisabled = "automation.disabled";

    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Plugin = Guid.Parse("aabbccdd-1111-2222-3333-444455556666");
    private static readonly Guid User = Guid.Parse("99999999-0000-0000-0000-000000000001");

    [Theory]
    [InlineData("{aabbccdd-1111-2222-3333-444455556666}")]
    [InlineData(" aabbccdd-1111-2222-3333-444455556666")]
    [InlineData("0xaabbccdd")]
    [InlineData("not-a-guid")]
    public void A_plugin_instance_id_that_is_not_a_plain_guid_is_refused(string value) =>
        FluentActions.Invoking(() => AlertFingerprint.Create(AlertKindCatalog.All["plugin.issue"],
                new Dictionary<string, string?> { ["pluginInstanceId"] = value, ["code"] = "c" }))
            .Should().Throw<ArgumentException>();

    [Fact]
    public void A_guid_in_either_plain_form_and_any_case_gives_one_fingerprint()
    {
        string Hash(string id) => AlertFingerprint.Create(AlertKindCatalog.All["plugin.issue"],
            new Dictionary<string, string?> { ["pluginInstanceId"] = id, ["code"] = "c" }).Hash;

        Hash(Plugin.ToString("D").ToUpperInvariant()).Should().Be(Hash(Plugin.ToString("N")));
    }

    [Fact]
    public void Fingerprint_canonical_form_sorts_parameters_lowercases_host_and_guid_and_keeps_omitted_optional_empty()
    {
        var plugin = AlertFingerprint.Create(AlertKindCatalog.All["plugin.issue"], new Dictionary<string, string?>
        {
            ["pluginInstanceId"] = Plugin.ToString("N").ToUpperInvariant(), ["code"] = "Code"
        });
        plugin.Canonical.Should().Be($"plugin.issue|code=Code|pluginInstanceId={Plugin:D}|subject=");
        plugin.Hash.Should().Be(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plugin.Canonical))).ToLowerInvariant());

        var egress = AlertFingerprint.Create(AlertKindCatalog.All["egress.denied"], new Dictionary<string, string?>
        {
            ["host"] = "EXAMPLE.com", ["port"] = "443", ["subsystem"] = "Sub"
        });
        egress.Canonical.Should().Be("egress.denied|host=example.com|pluginInstanceId=|port=443|subsystem=Sub");

        AlertFingerprint.Create(AlertKindCatalog.All["secrets.references_unresolved"], new Dictionary<string, string?>())
            .Canonical.Should().Be("secrets.references_unresolved");
    }

    [Fact]
    public void Fingerprint_treats_omitted_null_and_empty_optional_parameters_as_one_identity()
    {
        var kind = AlertKindCatalog.All["plugin.issue"];
        var required = new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString(), ["code"] = "c" };
        var omitted = AlertFingerprint.Create(kind, required);
        var empty = AlertFingerprint.Create(kind, new Dictionary<string, string?>(required) { ["subject"] = "" });
        var nullValue = AlertFingerprint.Create(kind, new Dictionary<string, string?>(required) { ["subject"] = null });
        var subject = AlertFingerprint.Create(kind, new Dictionary<string, string?>(required) { ["subject"] = "node-1" });
        omitted.Should().Be(empty);
        omitted.Should().Be(nullValue);
        omitted.Should().NotBe(subject);
        omitted.Parameters.Should().NotContainKey("subject");
        subject.Parameters["subject"].Should().Be("node-1");
    }

    [Fact]
    public void Fingerprint_gives_one_identity_to_every_guid_format()
    {
        var kind = AlertKindCatalog.All["plugin.load_fault"];
        AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString("N") })
            .Should().Be(AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString("D").ToUpperInvariant() }));
    }

    [Fact]
    public void Fingerprint_rejects_unknown_parameters_missing_required_ones_and_unregistered_kinds()
    {
        var kind = AlertKindCatalog.All["plugin.issue"];
        var values = new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString(), ["code"] = "c" };
        var unknown = () => AlertFingerprint.Create(kind, new Dictionary<string, string?>(values) { ["pluginInstanceID"] = "x" });
        var missing = () => AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString() });
        var blank = () => AlertFingerprint.Create(kind, new Dictionary<string, string?>(values) { ["code"] = " " });
        var foreign = () => AlertFingerprint.Create(kind with { Code = "plugin.other" }, values);
        var copy = () => AlertFingerprint.Create(kind with { MessageTemplate = "other" }, values);
        unknown.Should().Throw<ArgumentException>();
        missing.Should().Throw<ArgumentException>();
        blank.Should().Throw<ArgumentException>();
        foreign.Should().Throw<ArgumentException>();
        copy.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Fingerprint_distinguishes_kind_and_each_parameter_without_delimiter_collisions()
    {
        var tls = AlertKindCatalog.All["tls.certificate_rejected"];
        AlertFingerprint.Create(tls, new Dictionary<string, string?> { ["host"] = "h|issuer=i", ["issuer"] = "i2", ["subsystem"] = "s" })
            .Should().NotBe(AlertFingerprint.Create(tls, new Dictionary<string, string?> { ["host"] = "h", ["issuer"] = "i|issuer=i2", ["subsystem"] = "s" }));
        AlertFingerprint.Create(tls, new Dictionary<string, string?> { ["host"] = "h", ["issuer"] = "i", ["subsystem"] = "a%7Cb" })
            .Should().NotBe(AlertFingerprint.Create(tls, new Dictionary<string, string?> { ["host"] = "h", ["issuer"] = "i", ["subsystem"] = "a|b" }));
        var id = new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString() };
        AlertFingerprint.Create(AlertKindCatalog.All["plugin.load_fault"], id)
            .Should().NotBe(AlertFingerprint.Create(AlertKindCatalog.All["plugin.secret_unreadable"], id));
    }

    [Fact]
    public void Fingerprint_exposes_the_plugin_instance_only_when_the_kind_names_one()
    {
        AlertFingerprint.Create(AlertKindCatalog.All["plugin.load_fault"], new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString() })
            .PluginInstanceId.Should().Be(Plugin);
        Fp(WarnEvent).PluginInstanceId.Should().BeNull();
    }

    [Fact]
    public void Catalogue_entries_only_reference_their_own_fingerprint_parameters()
    {
        foreach (var kind in AlertKindCatalog.All.Values)
        {
            var placeholders = RoutePlaceholder().Matches(kind.FixRoute ?? "").Select(match => match.Groups[1].Value);
            var subject = kind.SubjectAccessParameter is null ? [] : new[] { kind.SubjectAccessParameter };
            kind.OptionalFingerprintParameters.Concat(subject).Concat(placeholders).Except(kind.FingerprintParameters)
                .Should().BeEmpty(kind.Code);
        }
    }

    [Fact]
    public void New_raise_starts_first_open_active_occurrence_with_the_row_columns()
    {
        var id = Guid.NewGuid();
        var kind = AlertKindCatalog.All["workload.diagnostic"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString(), ["code"] = "stuck" });
        var payload = new AlertPayload("msg", "hint", "flow", "https://docs", "{}");
        var alert = AlertTransition.Raise(kind, fingerprint, null, id, IssueSeverity.Warning, payload, 1, Now, []);
        alert.Id.Should().Be(id);
        alert.Kind.Should().Be("workload.diagnostic");
        alert.Fingerprint.Should().Be(fingerprint.Hash);
        alert.Parameters.Should().BeEquivalentTo(fingerprint.Parameters);
        alert.PluginInstanceId.Should().Be(Plugin);
        alert.Lifecycle.Should().Be(AlertLifecycle.Condition);
        alert.Payload.Should().Be(payload);
        alert.State.Should().Be(AlertState.Open);
        alert.Active.Should().BeTrue();
        alert.Occurrence.Should().Be(1);
        alert.OccurrenceCount.Should().Be(1);
        alert.FirstSeenAtUtc.Should().Be(Now);
        alert.LastSeenAtUtc.Should().Be(Now);
        alert.AttentionEpoch.Should().Be(1);
        alert.AttentionSinceUtc.Should().Be(Now);
        alert.AcknowledgedOccurrence.Should().BeNull();
        Raise(Cond, null, null, Now, delta: 4).OccurrenceCount.Should().Be(1);
    }

    [Fact]
    public void The_kind_fixes_the_lifecycle_severity_and_fingerprint_of_a_raise()
    {
        Open(WarnEvent).Lifecycle.Should().Be(AlertLifecycle.Event);
        Open(Cond).Lifecycle.Should().Be(AlertLifecycle.Condition);
        var fixedKind = AlertKindCatalog.All[WarnEvent];
        var wrongSeverity = () => AlertTransition.Raise(fixedKind, Fp(WarnEvent), null, Guid.NewGuid(), IssueSeverity.Error, Payload(), 1, Now, []);
        var wrongFingerprint = () => AlertTransition.Raise(fixedKind, Fp(AutomationDisabled), null, Guid.NewGuid(), IssueSeverity.Warning, Payload(), 1, Now, []);
        wrongSeverity.Should().Throw<ArgumentException>();
        wrongFingerprint.Should().Throw<ArgumentException>();

        var other = Raise(AutomationDisabled, null, null, Now);
        var rowOfAnotherFingerprint = () => Raise(WarnEvent, other with { Lifecycle = AlertLifecycle.Event }, null, Now);
        rowOfAnotherFingerprint.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Raise_validates_count_delta_row_id_and_utc()
    {
        var kind = AlertKindCatalog.All[WarnEvent];
        var zero = () => AlertTransition.Raise(kind, Fp(WarnEvent), null, Guid.NewGuid(), IssueSeverity.Warning, Payload(), 0, Now, []);
        var noId = () => AlertTransition.Raise(kind, Fp(WarnEvent), null, Guid.Empty, IssueSeverity.Warning, Payload(), 1, Now, []);
        var local = () => AlertTransition.Raise(kind, Fp(WarnEvent), null, Guid.NewGuid(), IssueSeverity.Warning, Payload(), 1, Now.ToOffset(TimeSpan.FromHours(2)), []);
        zero.Should().Throw<ArgumentOutOfRangeException>();
        noId.Should().Throw<ArgumentException>();
        local.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Repeated_condition_refreshes_without_counting_poll_and_updates_last_seen()
    {
        var prior = Open(Cond, IssueSeverity.Warning);
        var next = Raise(Cond, prior, IssueSeverity.Error, Now.AddMinutes(1), message: "new", delta: 4);
        next.OccurrenceCount.Should().Be(1);
        next.FirstSeenAtUtc.Should().Be(Now);
        next.LastSeenAtUtc.Should().Be(Now.AddMinutes(1));
        next.Severity.Should().Be(IssueSeverity.Error);
        next.Payload.Message.Should().Be("new");
    }

    [Fact]
    public void Repeated_event_adds_the_coalesced_count_delta_and_refreshes_last_seen()
    {
        var created = Raise(WarnEvent, null, null, Now, delta: 3);
        created.OccurrenceCount.Should().Be(3);
        var next = Raise(WarnEvent, created, null, Now.AddMinutes(1), delta: 5);
        next.OccurrenceCount.Should().Be(8);
        next.LastSeenAtUtc.Should().Be(Now.AddMinutes(1));
        next.Active.Should().BeTrue();
    }

    [Fact]
    public void Severity_rise_above_acknowledged_level_restarts_attention_and_keeps_the_acknowledgement_record()
    {
        var ack = AlertTransition.Acknowledge(Open(Cond, IssueSeverity.Warning), User, Now);
        var next = Raise(Cond, ack, IssueSeverity.Error, Now.AddMinutes(1));
        next.AttentionEpoch.Should().Be(2);
        next.AttentionSinceUtc.Should().Be(Now.AddMinutes(1));
        next.AcknowledgedSeverity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public void Condition_clear_resolves_and_sets_resolved_time()
    {
        var next = AlertTransition.Clear(Open(Cond), Now.AddMinutes(1));
        next.State.Should().Be(AlertState.Resolved);
        next.Active.Should().BeFalse();
        next.ResolvedAtUtc.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void Clearing_a_resolved_alert_changes_nothing()
    {
        var resolved = AlertTransition.Clear(Open(Cond), Now.AddMinutes(1));
        AlertTransition.Clear(resolved, Now.AddMinutes(9)).Should().Be(resolved);
    }

    [Fact]
    public void A_plain_clear_deactivates_an_alert_even_when_its_last_sighting_is_later_than_the_clear()
    {
        var seenLater = Open(WarnEvent) with { LastSeenAtUtc = Now.AddMinutes(2) };

        AlertTransition.Clear(seenLater, Now.AddMinutes(1)).Active.Should().BeFalse();
    }

    [Fact]
    public void A_clear_conditional_on_no_later_sighting_leaves_a_newer_state_alone_and_says_so()
    {
        var seenLater = Open(WarnEvent) with { LastSeenAtUtc = Now.AddMinutes(2) };

        AlertTransition.Clear(seenLater, Now.AddMinutes(3), unlessSeenAfter: Now.AddMinutes(1)).Should().Be(seenLater);
        AlertTransition.WasSeenAfter(seenLater, Now.AddMinutes(1)).Should().BeTrue();
        AlertTransition.Clear(seenLater, Now.AddMinutes(3), unlessSeenAfter: Now.AddMinutes(2)).Active.Should().BeFalse();
        AlertTransition.WasSeenAfter(seenLater, Now.AddMinutes(2)).Should().BeFalse();
    }

    [Fact]
    public void Event_clear_remains_open_inactive_until_acknowledged()
    {
        var next = AlertTransition.Clear(Open(WarnEvent), Now.AddMinutes(1));
        next.State.Should().Be(AlertState.Open);
        next.Active.Should().BeFalse();
        next.ResolvedAtUtc.Should().BeNull();
    }

    [Fact]
    public void A_disabled_automation_alert_resolves_when_its_automation_is_enabled_again_and_no_longer_needs_attention()
    {
        var disabled = Open(AutomationDisabled);
        AlertRules.NeedsAttention(disabled, [], Now).Should().BeTrue();

        var next = AlertTransition.Clear(disabled, Now.AddMinutes(1));

        next.State.Should().Be(AlertState.Resolved);
        AlertRules.NeedsAttention(next, [], Now.AddMinutes(1)).Should().BeFalse();
    }

    [Fact]
    public void A_stored_disabled_automation_row_of_the_event_lifecycle_takes_the_kind_lifecycle_when_raised_again()
    {
        var stored = Open(AutomationDisabled) with { Lifecycle = AlertLifecycle.Event };

        var raised = Raise(AutomationDisabled, stored, null, Now.AddMinutes(1));

        AlertTransition.Clear(raised, Now.AddMinutes(2)).State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public void An_open_disabled_automation_row_stored_with_the_event_lifecycle_resolves_when_cleared()
    {
        var active = Open(AutomationDisabled) with { Lifecycle = AlertLifecycle.Event };
        var inactive = active with { Active = false };

        foreach (var stored in new[] { active, inactive })
        {
            var cleared = AlertTransition.Clear(stored, Now.AddMinutes(1));
            cleared.State.Should().Be(AlertState.Resolved);
            AlertRules.NeedsAttention(cleared, [], Now.AddMinutes(1)).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("egress.denied")]
    [InlineData("tls.certificate_rejected")]
    [InlineData("device.rehomed")]
    public void A_cleared_event_still_needs_attention_until_it_is_acknowledged(string code)
    {
        var kind = AlertKindCatalog.All[code];
        var fingerprint = AlertFingerprint.Create(kind, kind.FingerprintParameters.ToDictionary(name => name, _ => (string?)Plugin.ToString()));
        var raised = AlertTransition.Raise(kind, fingerprint, null, Guid.NewGuid(), kind.Severity ?? IssueSeverity.Warning, Payload(), 1, Now, []);

        var cleared = AlertTransition.Clear(raised, Now.AddMinutes(1));

        cleared.State.Should().Be(AlertState.Open);
        AlertRules.NeedsAttention(cleared, [], Now.AddMinutes(1)).Should().BeTrue();
        AlertTransition.Acknowledge(cleared, User, Now.AddMinutes(2)).State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public void Clearing_an_event_resolves_it_only_when_the_acknowledgement_covers_its_severity()
    {
        var acknowledged = AlertTransition.Acknowledge(Open(WarnEvent), User, Now);
        AlertTransition.Clear(acknowledged, Now.AddMinutes(1)).State.Should().Be(AlertState.Resolved);
        var escalated = acknowledged with { Severity = IssueSeverity.Error };
        var cleared = AlertTransition.Clear(escalated, Now.AddMinutes(1));
        cleared.State.Should().Be(AlertState.Open);
        cleared.Active.Should().BeFalse();
    }

    [Fact]
    public void Acknowledging_a_condition_records_occurrence_severity_user_and_time()
    {
        var next = AlertTransition.Acknowledge(Open(Cond), User, Now.AddMinutes(3));
        next.State.Should().Be(AlertState.Open);
        next.AcknowledgedOccurrence.Should().Be(next.Occurrence);
        next.AcknowledgedSeverity.Should().Be(IssueSeverity.Warning);
        next.AcknowledgedBy.Should().Be(User);
        next.AcknowledgedAtUtc.Should().Be(Now.AddMinutes(3));
    }

    [Fact]
    public void Acknowledging_an_inactive_event_resolves_it_at_the_acknowledgement_time()
    {
        var inactive = AlertTransition.Clear(Open(WarnEvent), Now.AddMinutes(1));
        var next = AlertTransition.Acknowledge(inactive, User, Now.AddMinutes(2));
        next.State.Should().Be(AlertState.Resolved);
        next.ResolvedAtUtc.Should().Be(Now.AddMinutes(2));
    }

    [Fact]
    public void Acknowledging_an_active_event_stays_open_until_clear()
    {
        var next = AlertTransition.Acknowledge(Open(WarnEvent), User, Now);
        next.State.Should().Be(AlertState.Open);
        AlertTransition.Clear(next, Now.AddMinutes(1)).State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public void Acknowledging_a_resolved_alert_changes_nothing()
    {
        var resolved = AlertTransition.Acknowledge(AlertTransition.Clear(Open(WarnEvent), Now), User, Now.AddMinutes(1));
        AlertTransition.Acknowledge(resolved, User, Now.AddHours(1)).Should().Be(resolved);
    }

    [Fact]
    public void Raise_after_resolution_starts_a_new_event_occurrence()
    {
        var resolved = AlertTransition.Acknowledge(AlertTransition.Clear(Open(WarnEvent), Now), User, Now);
        var next = Raise(WarnEvent, resolved, null, Now.AddDays(1));
        next.State.Should().Be(AlertState.Open);
        next.Active.Should().BeTrue();
        next.ResolvedAtUtc.Should().BeNull();
        next.Occurrence.Should().Be(2);
        next.OccurrenceCount.Should().Be(2);
        next.AcknowledgedOccurrence.Should().BeNull();
        next.AcknowledgedBy.Should().BeNull();
        next.AttentionEpoch.Should().Be(2);
    }

    [Fact]
    public void Raise_after_resolution_starts_a_new_condition_occurrence_and_needs_attention_again()
    {
        var acknowledged = AlertTransition.Acknowledge(Open(Cond), User, Now);
        var resolved = AlertTransition.Clear(acknowledged, Now.AddMinutes(1));
        var next = Raise(Cond, resolved, IssueSeverity.Warning, Now.AddDays(1), delta: 3);
        next.Occurrence.Should().Be(2);
        next.OccurrenceCount.Should().Be(2);
        next.ResolvedAtUtc.Should().BeNull();
        next.AcknowledgedOccurrence.Should().BeNull();
        next.AcknowledgedAtUtc.Should().BeNull();
        next.AttentionEpoch.Should().Be(2);
        next.AttentionSinceUtc.Should().Be(Now.AddDays(1));
    }

    [Fact]
    public void Raising_an_open_inactive_event_again_makes_it_active_in_the_same_occurrence()
    {
        var inactive = AlertTransition.Clear(Open(WarnEvent), Now.AddMinutes(1));
        var next = Raise(WarnEvent, inactive, null, Now.AddMinutes(2));
        next.Active.Should().BeTrue();
        next.State.Should().Be(AlertState.Open);
        next.Occurrence.Should().Be(1);
        next.OccurrenceCount.Should().Be(2);
    }

    [Fact]
    public void Repeated_raise_at_acknowledged_severity_stays_acknowledged()
    {
        var acknowledged = AlertTransition.Acknowledge(Open(WarnEvent), User, Now);
        var next = Raise(WarnEvent, acknowledged, null, Now.AddMinutes(1));
        AlertRules.NeedsAttention(next, [], Now).Should().BeFalse();
        next.AttentionEpoch.Should().Be(1);
        next.AttentionSinceUtc.Should().Be(Now);
    }

    [Fact]
    public void A_suppressed_re_raise_after_resolution_does_not_restart_attention()
    {
        var alert = Open(Cond, IssueSeverity.Warning);
        var silence = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var resolved = AlertTransition.Clear(alert, Now.AddMinutes(1));
        var next = Raise(Cond, resolved, IssueSeverity.Warning, Now.AddMinutes(2), [silence]);
        next.AttentionEpoch.Should().Be(1);
        AlertRules.NeedsAttention(next, [silence], Now.AddMinutes(2)).Should().BeFalse();
    }

    [Fact]
    public void Raising_severity_above_suppressions_restarts_attention()
    {
        var alert = Open(Cond, IssueSeverity.Warning);
        var silence = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var updated = Raise(Cond, alert, IssueSeverity.Error, Now.AddMinutes(1), [silence]);
        updated.AttentionEpoch.Should().Be(2);
        AlertRules.NeedsAttention(updated, [silence], Now).Should().BeTrue();
    }

    [Theory]
    [InlineData(AlertSuppressionMode.Snoozed)]
    [InlineData(AlertSuppressionMode.Silenced)]
    public void Suppression_covers_its_severity_and_lower_only(AlertSuppressionMode mode)
    {
        AlertSuppression.Covers(IssueSeverity.Error, mode, Now.AddHours(1), IssueSeverity.Warning, Now).Should().BeTrue();
        AlertSuppression.Covers(IssueSeverity.Error, mode, Now.AddHours(1), IssueSeverity.Error, Now).Should().BeTrue();
        AlertSuppression.Covers(IssueSeverity.Warning, mode, Now.AddHours(1), IssueSeverity.Error, Now).Should().BeFalse();
    }

    [Fact]
    public void Expired_snooze_does_not_suppress_but_silence_does()
    {
        AlertSuppression.Covers(IssueSeverity.Error, AlertSuppressionMode.Snoozed, Now, IssueSeverity.Error, Now).Should().BeFalse();
        AlertSuppression.Covers(IssueSeverity.Error, AlertSuppressionMode.Silenced, null, IssueSeverity.Error, Now).Should().BeTrue();
    }

    [Theory]
    [InlineData(AlertSuppressionMode.Snoozed, IssueSeverity.Warning, true)]
    [InlineData(AlertSuppressionMode.Snoozed, IssueSeverity.Error, false)]
    [InlineData(AlertSuppressionMode.Silenced, IssueSeverity.Warning, true)]
    [InlineData(AlertSuppressionMode.Silenced, IssueSeverity.Error, false)]
    public void Needs_attention_applies_state_suppression_and_acknowledgement(AlertSuppressionMode mode, IssueSeverity severity, bool suppressed)
    {
        var alert = Open(Cond, severity);
        var suppression = Sup(alert, mode, IssueSeverity.Warning, Now.AddHours(1));
        AlertRules.NeedsAttention(alert, [suppression], Now).Should().Be(!suppressed);
        AlertRules.NeedsAttention(alert with { State = AlertState.Resolved }, [], Now).Should().BeFalse();
        AlertRules.NeedsAttention(alert with { AcknowledgedOccurrence = 1, AcknowledgedSeverity = IssueSeverity.Critical }, [], Now).Should().BeFalse();
    }

    [Fact]
    public void Info_alerts_never_need_attention_and_warning_alerts_do()
    {
        AlertRules.NeedsAttention(Open(Cond, IssueSeverity.Info), [], Now).Should().BeFalse();
        AlertRules.NeedsAttention(Open(Cond, IssueSeverity.Warning), [], Now).Should().BeTrue();
    }

    [Fact]
    public void An_acknowledgement_belongs_to_its_occurrence_and_severity()
    {
        var alert = Open(Cond, IssueSeverity.Warning) with { Occurrence = 2, AcknowledgedOccurrence = 1, AcknowledgedSeverity = IssueSeverity.Critical };
        AlertRules.NeedsAttention(alert, [], Now).Should().BeTrue();
        var current = alert with { AcknowledgedOccurrence = 2 };
        AlertRules.NeedsAttention(current, [], Now).Should().BeFalse();
        AlertRules.NeedsAttention(current with { Severity = IssueSeverity.Error, AcknowledgedSeverity = IssueSeverity.Warning }, [], Now).Should().BeTrue();
        AlertRules.NeedsAttention(current with { AcknowledgedSeverity = null }, [], Now).Should().BeTrue();
    }

    [Fact]
    public void Suppression_only_applies_to_its_fingerprint()
    {
        var alert = Open(Cond);
        var other = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Critical, null) with { Fingerprint = "other" };
        AlertRules.NeedsAttention(alert, [other], Now).Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(168)]
    public void Snooze_uses_each_supported_duration_and_records_who_when_and_what(int hours)
    {
        var alert = Open(Cond) with { PluginInstanceId = Plugin };
        var result = AlertTransition.Snooze(alert, TimeSpan.FromHours(hours), null, User, "note", Now);
        result.Mode.Should().Be(AlertSuppressionMode.Snoozed);
        result.Fingerprint.Should().Be(alert.Fingerprint);
        result.UntilUtc.Should().Be(Now.AddHours(hours));
        result.Severity.Should().Be(IssueSeverity.Warning);
        result.SetBy.Should().Be(User);
        result.SetAtUtc.Should().Be(Now);
        result.Note.Should().Be("note");
        result.PluginInstanceId.Should().Be(Plugin);
    }

    [Fact]
    public void Snooze_rejects_unsupported_duration()
    {
        var action = () => AlertTransition.Snooze(Open(Cond), TimeSpan.FromMinutes(30), null, User, null, Now);
        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Silence_is_set_at_the_current_severity_without_an_end()
    {
        var result = AlertTransition.Silence(Open(Cond, IssueSeverity.Warning), null, User, null, Now);
        result.Mode.Should().Be(AlertSuppressionMode.Silenced);
        result.Severity.Should().Be(IssueSeverity.Warning);
        result.UntilUtc.Should().BeNull();
        result.SetBy.Should().Be(User);
        result.SetAtUtc.Should().Be(Now);
        AlertRules.NeedsAttention(Raise(Cond, Open(Cond, IssueSeverity.Warning), IssueSeverity.Error, Now), [result], Now).Should().BeTrue();
    }

    [Fact]
    public void Setting_a_suppression_again_keeps_the_higher_level_of_the_same_mode_only()
    {
        var critical = Open(Cond, IssueSeverity.Critical);
        var warning = critical with { Severity = IssueSeverity.Warning };
        var error = critical with { Severity = IssueSeverity.Error };
        var silenceCritical = Sup(critical, AlertSuppressionMode.Silenced, IssueSeverity.Critical, null);
        var silenceWarning = Sup(critical, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var snoozeCritical = Sup(critical, AlertSuppressionMode.Snoozed, IssueSeverity.Critical, Now.AddHours(1));

        AlertTransition.Silence(warning, silenceCritical, User, null, Now).Severity.Should().Be(IssueSeverity.Critical);
        AlertTransition.Silence(error, silenceWarning, User, null, Now).Severity.Should().Be(IssueSeverity.Error);
        AlertTransition.Silence(warning, snoozeCritical, User, null, Now).Severity.Should().Be(IssueSeverity.Warning);
        AlertTransition.Snooze(warning, TimeSpan.FromHours(1), snoozeCritical, User, null, Now).Severity.Should().Be(IssueSeverity.Critical);
        AlertTransition.Snooze(error, TimeSpan.FromHours(1), snoozeCritical with { Severity = IssueSeverity.Warning }, User, null, Now).Severity.Should().Be(IssueSeverity.Error);
        AlertTransition.Snooze(warning, TimeSpan.FromHours(1), silenceCritical, User, null, Now).Severity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public void An_expired_snooze_does_not_lift_a_new_snooze()
    {
        var critical = Open(Cond, IssueSeverity.Critical);
        var expired = Sup(critical, AlertSuppressionMode.Snoozed, IssueSeverity.Critical, Now);
        AlertTransition.Snooze(critical with { Severity = IssueSeverity.Warning }, TimeSpan.FromHours(1), expired, User, null, Now)
            .Severity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public void A_suppression_of_another_alert_is_refused()
    {
        var alert = Open(Cond);
        var other = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null) with { Fingerprint = "other" };
        var silence = () => AlertTransition.Silence(alert, other, User, null, Now);
        var snooze = () => AlertTransition.Snooze(alert, TimeSpan.FromHours(1), other, User, null, Now);
        silence.Should().Throw<ArgumentException>();
        snooze.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Removing_a_suppression_restarts_attention_only_when_the_alert_then_needs_it()
    {
        var alert = Open(Cond);
        var silence = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var removed = AlertTransition.ApplySuppressionChange(alert, [silence], [], Now.AddMinutes(1));
        removed.AttentionEpoch.Should().Be(2);
        removed.AttentionSinceUtc.Should().Be(Now.AddMinutes(1));

        var acknowledged = AlertTransition.Acknowledge(alert, User, Now);
        AlertTransition.ApplySuppressionChange(acknowledged, [silence], [], Now).AttentionEpoch.Should().Be(1);
        AlertTransition.ApplySuppressionChange(alert, [], [silence], Now).AttentionEpoch.Should().Be(1);
    }

    [Fact]
    public void Expiring_a_snooze_restarts_attention_unless_something_else_still_covers_the_alert()
    {
        var alert = Open(Cond);
        var snooze = AlertTransition.Snooze(alert, TimeSpan.FromHours(1), null, User, null, Now);
        var expiry = Now.AddHours(1);
        var expired = AlertTransition.SnoozeExpired(alert, snooze, [], expiry);
        expired.AttentionEpoch.Should().Be(2);
        expired.AttentionSinceUtc.Should().Be(expiry);
        var silence = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        AlertTransition.SnoozeExpired(alert, snooze, [silence], expiry).AttentionEpoch.Should().Be(1);
    }

    [Fact]
    public void Expiring_a_snooze_does_not_restart_attention_the_alert_never_stopped_having()
    {
        var alert = Open(Cond, IssueSeverity.Warning);
        var snooze = AlertTransition.Snooze(alert, TimeSpan.FromHours(1), null, User, null, Now);
        var escalated = Raise(Cond, alert, IssueSeverity.Error, Now.AddMinutes(10), [snooze]);
        escalated.AttentionEpoch.Should().Be(2);
        AlertTransition.SnoozeExpired(escalated, snooze, [], Now.AddHours(1)).AttentionEpoch.Should().Be(2);
    }

    [Fact]
    public void Only_an_expired_snooze_of_the_same_alert_can_be_processed()
    {
        var alert = Open(Cond);
        var silence = Sup(alert, AlertSuppressionMode.Silenced, IssueSeverity.Warning, null);
        var snooze = Sup(alert, AlertSuppressionMode.Snoozed, IssueSeverity.Warning, Now.AddHours(1));
        var wrongMode = () => AlertTransition.SnoozeExpired(alert, silence with { UntilUtc = Now }, [], Now.AddDays(1));
        var silenced = () => AlertTransition.SnoozeExpired(alert, silence, [], Now.AddDays(1));
        var notYet = () => AlertTransition.SnoozeExpired(alert, snooze, [], Now.AddMinutes(1));
        var foreign = () => AlertTransition.SnoozeExpired(alert, snooze with { Fingerprint = "other" }, [], Now.AddHours(2));
        wrongMode.Should().Throw<ArgumentException>();
        silenced.Should().Throw<ArgumentException>();
        notYet.Should().Throw<ArgumentException>();
        foreign.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Epoch_changes_only_when_attention_restarts()
    {
        var alert = Open(WarnEvent);
        AlertRules.AdvanceAttentionEpoch(alert, false, true, Now.AddMinutes(1)).AttentionEpoch.Should().Be(2);
        AlertRules.AdvanceAttentionEpoch(alert, false, false, Now.AddMinutes(1)).AttentionEpoch.Should().Be(1);
        AlertRules.AdvanceAttentionEpoch(alert, true, true, Now.AddMinutes(1)).AttentionEpoch.Should().Be(1);
        AlertRules.AdvanceAttentionEpoch(alert, true, false, Now.AddMinutes(1)).AttentionEpoch.Should().Be(1);
    }

    [Fact]
    public void Retention_uses_the_strict_age_of_the_last_change_or_the_end_the_configured_period_and_never_removes_active_rows()
    {
        foreach (var days in new[] { 7, 30 })
        {
            var retention = TimeSpan.FromDays(days);
            var threshold = Now - retention;
            AlertRules.ShouldPurge(false, threshold.AddTicks(-1), null, Now, retention).Should().BeTrue();
            AlertRules.ShouldPurge(false, threshold, null, Now, retention).Should().BeFalse();
            AlertRules.ShouldPurge(false, threshold.AddYears(-1), threshold.AddTicks(-1), Now, retention).Should().BeTrue();
            AlertRules.ShouldPurge(false, threshold.AddYears(-1), threshold, Now, retention).Should().BeFalse();
            AlertRules.ShouldPurge(true, threshold.AddYears(-1), null, Now, retention).Should().BeFalse();
        }

        AlertRules.ShouldPurge(false, Now.AddDays(-10), null, Now, TimeSpan.FromDays(7)).Should().BeTrue();
        AlertRules.ShouldPurge(false, Now.AddDays(-10), null, Now, TimeSpan.FromDays(30)).Should().BeFalse();
    }

    [Fact]
    public void Retention_and_transitions_reject_non_positive_retention_and_non_utc_times()
    {
        var alert = Open(Cond);
        var local = Now.ToOffset(TimeSpan.FromHours(1));
        var zero = () => AlertRules.ShouldPurge(false, Now, null, Now, TimeSpan.Zero);
        var purge = () => AlertRules.ShouldPurge(false, local, null, Now, TimeSpan.FromDays(1));
        var clear = () => AlertTransition.Clear(alert, local);
        var acknowledge = () => AlertTransition.Acknowledge(alert, User, local);
        var snooze = () => AlertTransition.Snooze(alert, TimeSpan.FromHours(1), null, User, null, local);
        var silence = () => AlertTransition.Silence(alert, null, User, null, local);
        var attention = () => AlertRules.NeedsAttention(alert, [], local);
        zero.Should().Throw<ArgumentOutOfRangeException>();
        purge.Should().Throw<ArgumentException>();
        clear.Should().Throw<ArgumentException>();
        acknowledge.Should().Throw<ArgumentException>();
        snooze.Should().Throw<ArgumentException>();
        silence.Should().Throw<ArgumentException>();
        attention.Should().Throw<ArgumentException>();
    }

    private static IReadOnlyDictionary<string, string?> Params(string code) => code switch
    {
        Cond => new Dictionary<string, string?> { ["pluginInstanceId"] = Plugin.ToString(), ["code"] = "stuck" },
        AutomationDisabled => new Dictionary<string, string?> { ["automationId"] = Plugin.ToString() },
        WarnEvent => new Dictionary<string, string?> { ["workflowId"] = Plugin.ToString() },
        _ => new Dictionary<string, string?>()
    };

    private static AlertFingerprint Fp(string code) => AlertFingerprint.Create(AlertKindCatalog.All[code], Params(code));

    private static AlertPayload Payload(string message = "m") => new(message, null, null, null, null);

    private static AlertSuppression Sup(AlertRecord alert, AlertSuppressionMode mode, IssueSeverity severity, DateTimeOffset? until) =>
        new(alert.Fingerprint, mode, severity, until, User, Now, null, null);

    private static AlertRecord Open(string code, IssueSeverity? severity = null) => Raise(code, null, severity, Now);

    private static AlertRecord Raise(string code, AlertRecord? current, IssueSeverity? severity, DateTimeOffset now,
        IReadOnlyCollection<AlertSuppression>? suppressions = null, int delta = 1, string message = "m")
    {
        var kind = AlertKindCatalog.All[code];
        return AlertTransition.Raise(kind, Fp(code), current, Guid.NewGuid(), severity ?? kind.Severity ?? IssueSeverity.Warning,
            Payload(message), delta, now, suppressions ?? []);
    }

    [GeneratedRegex("{(\\w+)}")]
    private static partial Regex RoutePlaceholder();
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotPendingAlertTests
{
    private const string Feature = "snapshot-test";

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();
    private readonly IOpenAlertReader open = Substitute.For<IOpenAlertReader>();

    private AppliedSnapshotPendingAlerts Alerts() => new(alerts, open, time, NullLogger<AppliedSnapshotPendingAlerts>.Instance);

    private AppliedSnapshotHead Pending(TimeSpan age, string reason = "A workload still runs on the provider.") => new(
        Feature, 1, new string('a', 64), 1, new string('b', 64), "provider_in_use", reason, time.GetUtcNow() - age, 1, null, null, null, null);

    private static AppliedSnapshotHead Settled() => new(Feature, 2, new string('b', 64), 2, null, null, null, null, 2, null, null, null, null);

    private AppliedSnapshotHead EffectsFailing(TimeSpan age, string error = "The activation effects failed and are repeated until they succeed.") => new(
        Feature, 1, new string('a', 64), 1, null, null, null, null, null, error, time.GetUtcNow() - age, null, null);

    private AppliedSnapshotHead Released(TimeSpan age) => new(
        Feature, null, null, 1, null, null, null, null, null, null, null, "r2", time.GetUtcNow() - age);

    private AppliedSnapshotHead Both(TimeSpan pendingAge, TimeSpan effectsAge) => new(
        Feature, 1, new string('a', 64), 1, new string('b', 64), "provider_in_use", "A workload still runs on the provider.", time.GetUtcNow() - pendingAge, null,
        "The activation effects failed and are repeated until they succeed.", time.GetUtcNow() - effectsAge, null, null);

    [Fact]
    public async Task A_reason_that_blocks_for_less_than_fifteen_minutes_raises_nothing()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(14))], CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task A_reason_that_blocks_for_fifteen_minutes_raises_configuration_pending_naming_the_feature_and_the_reason()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(15))], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(request => request.Fingerprint.Kind == "configuration.pending"
                && request.Payload.Message.Contains(Feature) && request.Payload.Message.Contains("A workload still runs on the provider.")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_alert_clears_once_the_declaration_is_active_and_nothing_is_pending()
    {
        var alert = new OpenAlertRef("fp", "configuration.pending", new Dictionary<string, string> { ["feature"] = Feature }, null);
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([alert]);

        await Alerts().ReconcileAsync([Settled()], CancellationToken.None);

        await alerts.Received(1).ClearAsync("fp", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pending_alert_of_a_replica_waiting_for_a_restart_is_left_alone()
    {
        var alert = new OpenAlertRef("fp", "configuration.pending", new Dictionary<string, string> { ["feature"] = Feature, ["replica"] = "reeve-0" }, null);
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([alert]);

        await Alerts().ReconcileAsync([Settled()], CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default, default);
    }

    [Fact]
    public async Task The_alert_clears_when_the_head_row_is_gone()
    {
        var alert = new OpenAlertRef("fp", "configuration.pending", new Dictionary<string, string> { ["feature"] = Feature }, null);
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([alert]);

        await Alerts().ReconcileAsync([], CancellationToken.None);

        await alerts.Received(1).ClearAsync("fp", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_fifteen_minutes_run_on_the_fake_clock_from_the_time_the_reason_began()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        var head = Pending(TimeSpan.Zero);

        await Alerts().ReconcileAsync([head], CancellationToken.None);
        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
        time.Advance(AppliedSnapshotPendingAlerts.After);
        await Alerts().ReconcileAsync([head], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Effects_that_have_failed_for_fifteen_minutes_raise_the_alert_naming_the_feature_and_the_error()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([EffectsFailing(TimeSpan.FromMinutes(14))], CancellationToken.None);
        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
        await Alerts().ReconcileAsync([EffectsFailing(TimeSpan.FromMinutes(15), "Token (vault:kv/app#token) cannot be resolved on this replica.")], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.Contains(Feature) && request.Payload.Message.Contains("vault:kv/app#token")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_raised_for_failing_effects_while_the_refusal_is_young_carries_no_refusal_code()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Both(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(20))], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(request => request.Payload.MetadataJson!.Contains("\"code\":null")),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_release_of_the_head_on_its_own_raises_no_alert()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Released(TimeSpan.FromDays(2))], CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(1, 20)]
    [InlineData(20, 20)]
    public async Task Either_condition_being_fifteen_minutes_old_raises_one_alert_for_the_feature(int pendingMinutes, int effectsMinutes)
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Both(TimeSpan.FromMinutes(pendingMinutes), TimeSpan.FromMinutes(effectsMinutes))], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Neither_condition_being_fifteen_minutes_old_raises_nothing_when_both_are_set()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Alerts().ReconcileAsync([Both(TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(14))], CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task An_alert_stays_open_while_the_other_condition_is_still_old_when_one_of_them_clears()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([OpenFor(Hash(Feature), Feature)]);

        await Alerts().ReconcileAsync([EffectsFailing(TimeSpan.FromMinutes(40))], CancellationToken.None);

        await alerts.DidNotReceive().ClearAsync(Hash(Feature), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    private static OpenAlertRef OpenFor(string fingerprint, string feature) =>
        new(fingerprint, "configuration.pending", new Dictionary<string, string> { ["feature"] = feature }, null);

    private static string Hash(string feature) => Reeve.Domain.Alerts.AlertFingerprint.Create(
        Reeve.Domain.Alerts.AlertKindCatalog.All["configuration.pending"], new Dictionary<string, string?> { ["feature"] = feature }).Hash;

    [Fact]
    public async Task A_still_pending_feature_keeps_one_alert_and_a_row_of_it_under_another_fingerprint_is_cleared()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([OpenFor(Hash(Feature), Feature), OpenFor("earlier-fingerprint", Feature)]);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20))], CancellationToken.None);

        await alerts.Received(1).ClearAsync("earlier-fingerprint", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await alerts.DidNotReceive().ClearAsync(Hash(Feature), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_that_still_has_a_pending_reason_stays_open_while_the_alert_of_a_settled_feature_clears()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([OpenFor(Hash(Feature), Feature), OpenFor("settled", "other-feature")]);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20))], CancellationToken.None);

        await alerts.DidNotReceive().ClearAsync(Hash(Feature), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await alerts.Received(1).ClearAsync("settled", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_open_alert_that_names_no_feature_is_cleared()
    {
        var anonymous = new OpenAlertRef("anonymous", "configuration.pending", new Dictionary<string, string>(), null);
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([anonymous]);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20))], CancellationToken.None);

        await alerts.Received(1).ClearAsync("anonymous", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reason_too_long_for_an_alert_is_cut_and_the_alert_is_still_raised()
    {
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        var reason = new string('r', 5000);

        await Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20), reason)], CancellationToken.None);

        await alerts.Received(1).RaiseAsync(
            Arg.Is<AlertRaiseRequest>(request => request.Payload.Message.Length < reason.Length && request.Payload.Message.Contains(Feature)),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_that_cannot_be_raised_does_not_stop_the_stale_ones_from_clearing()
    {
        alerts.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("The alert store is down.")));
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([OpenFor("settled", "other-feature")]);

        var reconcile = () => Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20))], CancellationToken.None);

        await reconcile.Should().NotThrowAsync();
        await alerts.Received(1).ClearAsync("settled", time.GetUtcNow(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_that_cannot_be_cleared_does_not_fail_the_pass()
    {
        alerts.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new InvalidOperationException("The alert store is down.")));
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([OpenFor("settled", "other-feature")]);

        var reconcile = () => Alerts().ReconcileAsync([], CancellationToken.None);

        await reconcile.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_failure_to_raise_that_arrives_with_a_cancellation_is_not_swallowed()
    {
        using var cancelled = new CancellationTokenSource();
        alerts.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cancelled.Cancel();
            return Task.FromException(new InvalidOperationException("The alert store is down."));
        });
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        var reconcile = () => Alerts().ReconcileAsync([Pending(TimeSpan.FromMinutes(20))], cancelled.Token);

        await reconcile.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_failure_to_clear_that_arrives_with_a_cancellation_is_not_swallowed()
    {
        using var cancelled = new CancellationTokenSource();
        alerts.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cancelled.Cancel();
            return Task.FromException<bool>(new InvalidOperationException("The alert store is down."));
        });
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([OpenFor("settled", "other-feature")]);

        var reconcile = () => Alerts().ReconcileAsync([], cancelled.Token);

        await reconcile.Should().ThrowAsync<InvalidOperationException>();
    }
}

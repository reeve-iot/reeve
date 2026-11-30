using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Application.Tests.Alerts;

public sealed class AlertActionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.Parse("99999999-0000-0000-0000-000000000001");
    private static readonly Guid AlertId = Guid.Parse("11111111-0000-0000-0000-000000000001");

    private readonly IAlertQuery query = Substitute.For<IAlertQuery>();
    private readonly IAlertRegistry registry = Substitute.For<IAlertRegistry>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly AlertActionService service;

    public AlertActionServiceTests()
    {
        clock.UtcNow.Returns(Now);
        registry.AcknowledgeAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        registry.SnoozeAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(true);
        registry.SilenceAsync(default!, default, default, default, default).ReturnsForAnyArgs(true);
        registry.RemoveSuppressionAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        service = new AlertActionService(query, registry, audit, clock);
    }

    private static AlertViewer Viewer(params string[] codes) => new(UserId, new HashSet<string>(codes, StringComparer.Ordinal));

    private void Visible(string kind, bool suppressed = false) =>
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns(new AlertListItem(
            new AlertRecord(AlertId, "fp-" + kind, kind, new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
                new AlertPayload("msg", null, null, null, null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
            true, suppressed, []));

    private void Invisible() =>
        query.GetAsync(Arg.Any<AlertViewer>(), AlertId, Arg.Any<CancellationToken>()).Returns((AlertListItem?)null);

    private void NothingWasChanged()
    {
        registry.ReceivedCalls().Should().BeEmpty();
        audit.ReceivedCalls().Should().BeEmpty();
    }

    public static TheoryData<string> Actions => new() { "ack", "snooze", "silence", "unsnooze", "unsilence" };

    private Task<AlertActionStatus> Run(string action, AlertViewer viewer) => action switch
    {
        "ack" => service.AcknowledgeAsync(viewer, AlertId),
        "snooze" => service.SnoozeAsync(viewer, AlertId, AlertSnoozeDuration.OneDay, "note"),
        "silence" => service.SilenceAsync(viewer, AlertId, "note"),
        "unsnooze" => service.UnsnoozeAsync(viewer, AlertId),
        _ => service.UnsilenceAsync(viewer, AlertId)
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task An_alert_the_caller_cannot_see_is_not_found_and_nothing_is_changed(string action)
    {
        Invisible();

        (await Run(action, Viewer(PermissionCodes.IntegrationsManage))).Should().Be(AlertActionStatus.NotFound);

        NothingWasChanged();
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task A_caller_who_sees_the_alert_but_lacks_the_act_permission_is_refused_and_nothing_is_changed(string action)
    {
        Visible("plugin.secret_unreadable");

        (await Run(action, Viewer(PermissionCodes.IntegrationsManage))).Should().Be(AlertActionStatus.Forbidden);

        NothingWasChanged();
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task A_caller_with_the_act_permission_is_not_refused(string action)
    {
        Visible("plugin.secret_unreadable");

        (await Run(action, Viewer(PermissionCodes.IntegrationsManage, PermissionCodes.SecretsBind))).Should().Be(AlertActionStatus.Done);
    }

    [Fact]
    public async Task Acknowledging_records_the_user_and_writes_one_audit_event_naming_the_user_fingerprint_and_kind()
    {
        Visible("egress.denied");

        await service.AcknowledgeAsync(Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage), AlertId);

        await registry.Received(1).AcknowledgeAsync("fp-egress.denied", UserId, Now, Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry =>
            entry.ActorUserId == UserId && entry.Action == "alerts.acknowledged" && entry.EntityId == AlertId
            && entry.Metadata!.ToString()!.Contains("fp-egress.denied") && entry.Metadata.ToString()!.Contains("egress.denied")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(AlertSnoozeDuration.OneHour, 1)]
    [InlineData(AlertSnoozeDuration.OneDay, 24)]
    [InlineData(AlertSnoozeDuration.SevenDays, 168)]
    public async Task Snoozing_hides_the_alert_for_the_chosen_time_and_is_audited(AlertSnoozeDuration duration, int hours)
    {
        Visible("egress.denied");

        await service.SnoozeAsync(Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage), AlertId, duration, "away");

        await registry.Received(1).SnoozeAsync("fp-egress.denied", TimeSpan.FromHours(hours), UserId, "away", Now, Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "alerts.snoozed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Silencing_and_the_two_reversals_each_write_their_own_audit_event()
    {
        Visible("egress.denied");
        var viewer = Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage);

        await service.SilenceAsync(viewer, AlertId, null);
        await service.UnsnoozeAsync(viewer, AlertId);
        await service.UnsilenceAsync(viewer, AlertId);

        await registry.Received(1).SilenceAsync("fp-egress.denied", UserId, null, Now, Arg.Any<CancellationToken>());
        await registry.Received(1).RemoveSuppressionAsync("fp-egress.denied", AlertSuppressionMode.Snoozed, Now, Arg.Any<CancellationToken>());
        await registry.Received(1).RemoveSuppressionAsync("fp-egress.denied", AlertSuppressionMode.Silenced, Now, Arg.Any<CancellationToken>());
        var actions = audit.ReceivedCalls().Select(call => ((AuditEntry)call.GetArguments()[0]!).Action).ToArray();
        actions.Should().Equal("alerts.silenced", "alerts.unsnoozed", "alerts.unsilenced");
    }

    [Fact]
    public async Task Reversing_a_suppression_that_is_not_set_reports_nothing_to_remove_and_writes_no_audit_event()
    {
        Visible("egress.denied");
        registry.RemoveSuppressionAsync(default!, default, default, default).ReturnsForAnyArgs(false);

        (await service.UnsnoozeAsync(Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage), AlertId))
            .Should().Be(AlertActionStatus.NothingToRemove);

        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_alert_purged_between_the_check_and_the_write_is_not_found_and_not_audited()
    {
        Visible("egress.denied");
        registry.AcknowledgeAsync(default!, default, default, default).ReturnsForAnyArgs(false);

        (await service.AcknowledgeAsync(Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage), AlertId))
            .Should().Be(AlertActionStatus.NotFound);

        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_aborted_after_the_write_committed_still_gets_its_audit_event()
    {
        Visible("egress.denied");
        using var aborted = new CancellationTokenSource();
        registry.AcknowledgeAsync(default!, default, default, default).ReturnsForAnyArgs(_ =>
        {
            aborted.Cancel();
            return Task.FromResult(true);
        });
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

        var status = await service.AcknowledgeAsync(Viewer(PermissionCodes.EgressView, PermissionCodes.EgressManage), AlertId, aborted.Token);

        status.Should().Be(AlertActionStatus.Done);
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "alerts.acknowledged"), Arg.Any<CancellationToken>());
    }
}

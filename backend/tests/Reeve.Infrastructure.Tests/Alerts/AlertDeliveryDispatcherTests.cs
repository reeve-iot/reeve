using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertDeliveryDispatcherTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SinkId = Guid.NewGuid();

    private readonly FakeTimeProvider _time = new(Now);
    private IFeatureConfig<HomeConfig> _home = HomeConfigs.Default;
    private readonly FakeOutbox _outbox = new();
    private readonly FakeRecheck _recheck = new();
    private readonly INotificationSink _sink = Substitute.For<INotificationSink>();
    private readonly Dictionary<Guid, INotificationSink?> _running = new();

    private AlertDeliveryDispatcher Dispatcher()
    {
        var resolver = Substitute.For<IAlertNotificationSinkResolver>();
        resolver.Resolve(Arg.Any<Guid>()).Returns(call => _running.GetValueOrDefault(call.Arg<Guid>()));
        return new AlertDeliveryDispatcher(_outbox, _recheck, resolver, _home, _time, NullLogger<AlertDeliveryDispatcher>.Instance);
    }

    private Task DeliverAsync(CancellationToken cancellationToken) => Dispatcher().DeliverAsync(_outbox.Claimable, cancellationToken);

    private AlertDeliveryOutboxRow Row(long id, int attempts = 0, Guid? sink = null)
    {
        var row = new AlertDeliveryOutboxRow
        {
            Id = id, AlertId = Guid.NewGuid(), Fingerprint = "fp" + id, Occurrence = 1, Severity = IssueSeverity.Error,
            SinkInstanceId = sink ?? SinkId, Title = "Title " + id, Message = "Message " + id, Level = "error",
            State = "Pending", Attempts = attempts, ClaimToken = Guid.NewGuid(), CreatedAtUtc = Now, ExpiresAtUtc = Now.AddHours(24),
        };
        _outbox.Claimable.Add(row);
        return row;
    }

    private AlertDeliveryOutboxRow UserRow(long id, Guid userId)
    {
        var row = Row(id);
        (row.AlertId, row.Fingerprint, row.Occurrence, row.Severity) = (null, null, null, null);
        row.UserNotificationId = id * 100;
        _outbox.Recipients[row.UserNotificationId.Value] = userId;
        return row;
    }

    [Fact]
    public async Task A_row_is_sent_with_its_title_message_and_level_and_no_user_then_marked_sent()
    {
        var row = Row(1);
        _running[SinkId] = _sink;

        await DeliverAsync(CancellationToken.None);

        await _sink.Received(1).SendNotificationAsync("Title 1", "Message 1", "error", null, Arg.Any<CancellationToken>());
        _outbox.Outcomes.Should().ContainSingle().Which.Should().Be(("Sent", row.Id, row.ClaimToken, (string?)null));
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 120)]
    [InlineData(3, 600)]
    [InlineData(4, 1800)]
    [InlineData(40, 1800)]
    public async Task A_failing_send_waits_longer_with_each_attempt_up_to_half_an_hour(int attempts, int seconds)
    {
        Row(1, attempts - 1);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new HttpRequestException("down")));

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Should().ContainSingle().Which.Should().Match<(string Kind, long Id, Guid? Token, string? Error)>(
            o => o.Kind == $"Reschedule:{seconds}" && o.Error!.Contains("HttpRequestException") && o.Error.Contains("down"));
    }

    [Fact]
    public async Task A_sink_that_is_not_running_gets_its_row_back_for_30_seconds_and_no_attempt_is_counted()
    {
        Row(1, 7);

        await DeliverAsync(CancellationToken.None);

        _outbox.AttemptsBegun.Should().BeEmpty();
        var outcome = _outbox.Outcomes.Should().ContainSingle().Which;
        outcome.Kind.Should().Be("Reschedule:30");
        outcome.Error.Should().Contain(nameof(SinkNotRunningException));
    }

    [Fact]
    public async Task A_row_is_retried_until_it_is_a_day_old_and_then_fails_with_its_last_error()
    {
        var row = Row(1, 47);
        row.LastError = "HttpRequestException: down";
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new HttpRequestException("down")));

        _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        await DeliverAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(1));
        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => o.Kind).Should().Equal("Reschedule:1800", "Failed");
        _outbox.Outcomes[1].Error.Should().Be("HttpRequestException: down");
        await _sink.ReceivedWithAnyArgs(1).SendNotificationAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_user_row_is_sent_to_its_user_with_the_message_as_written()
    {
        var user = Guid.NewGuid();
        UserRow(1, user);
        _running[SinkId] = _sink;

        _time.Advance(TimeSpan.FromMinutes(5));
        await DeliverAsync(CancellationToken.None);

        await _sink.Received(1).SendNotificationAsync("Title 1", "Message 1", "error", user, Arg.Any<CancellationToken>());
        _outbox.Outcomes.Should().ContainSingle().Which.Kind.Should().Be("Sent");
    }

    [Fact]
    public async Task A_user_row_sent_late_starts_with_the_time_it_was_written_in_the_homes_time_zone()
    {
        var user = Guid.NewGuid();
        UserRow(1, user);
        _running[SinkId] = _sink;
        _home = HomeConfigs.Of(new HomeConfig("Home", null, null, 100, "Europe/Berlin", null, null));

        _time.Advance(TimeSpan.FromMinutes(6));
        await DeliverAsync(CancellationToken.None);

        await _sink.Received(1).SendNotificationAsync("Title 1", "(14:00) Message 1", "error", user, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_row_sent_late_keeps_its_message()
    {
        Row(1);
        _running[SinkId] = _sink;

        _time.Advance(TimeSpan.FromHours(3));
        await DeliverAsync(CancellationToken.None);

        await _sink.Received(1).SendNotificationAsync("Title 1", "Message 1", "error", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_row_suppressed_or_deselected_at_dispatch_is_skipped_without_a_send()
    {
        var skipped = Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _recheck.Skip.Add(skipped.Id);

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Skipped", 1L), ("Sent", 2L));
        await _sink.Received(1).SendNotificationAsync("Title 2", Arg.Any<string>(), Arg.Any<string?>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task One_failing_row_does_not_stop_the_next()
    {
        Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(call =>
            call.ArgAt<string>(0) == "Title 1" ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask);

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Reschedule:30", 1L), ("Sent", 2L));
    }

    [Fact]
    public async Task A_row_whose_outcome_cannot_be_written_does_not_stop_the_next()
    {
        Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _outbox.ThrowOnSentFor = 1;

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Sent", 2L));
    }

    [Fact]
    public async Task A_sink_cancellation_that_is_not_the_pass_cancelling_counts_as_a_failure()
    {
        Row(1);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new OperationCanceledException()));

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Should().ContainSingle().Which.Kind.Should().Be("Reschedule:30");
    }

    [Fact]
    public async Task Cancelling_the_pass_leaves_the_row_in_flight_and_the_rest_untouched_without_an_outcome()
    {
        Row(1);
        Row(2);
        _running[SinkId] = _sink;
        using var leadership = new CancellationTokenSource();
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            leadership.Cancel();
            return Task.FromCanceled(call.Arg<CancellationToken>());
        });

        var pass = () => DeliverAsync(leadership.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        _outbox.Outcomes.Should().BeEmpty();
        await _sink.Received(1).SendNotificationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_row_that_is_no_longer_pending_when_its_turn_comes_is_not_sent()
    {
        var superseded = Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _outbox.NotPending.Add(superseded.Id);

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Sent", 2L));
        await _sink.DidNotReceive().SendNotificationAsync("Title 1", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_suppression_that_lands_during_the_pass_is_seen_by_the_rows_not_yet_sent()
    {
        Row(1);
        var later = Row(2);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(_ =>
        {
            _recheck.Skip.Add(later.Id);
            return Task.CompletedTask;
        });

        await DeliverAsync(CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Sent", 1L), ("Skipped", 2L));
    }

    [Fact]
    public async Task Only_the_rows_a_pass_reaches_spend_an_attempt()
    {
        var skipped = Row(1);
        Row(2);
        Row(3);
        _running[SinkId] = _sink;
        _recheck.Skip.Add(skipped.Id);
        using var leadership = new CancellationTokenSource();
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            leadership.Cancel();
            return Task.FromCanceled(call.Arg<CancellationToken>());
        });

        var pass = () => DeliverAsync(leadership.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        _outbox.AttemptsBegun.Should().Equal(2L);
    }

    private sealed class FakeRecheck : IAlertDeliveryRecheck
    {
        public HashSet<long> Skip { get; } = [];

        public Task<IReadOnlySet<long>> RowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, DateTimeOffset now, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlySet<long>>(Skip);
        }
    }

    private sealed class FakeOutbox : IAlertDeliveryOutbox
    {
        public List<AlertDeliveryOutboxRow> Claimable { get; } = [];
        public List<(string Kind, long Id, Guid? Token, string? Error)> Outcomes { get; } = [];
        public long? ThrowOnSentFor { get; set; }
        public HashSet<long> NotPending { get; } = [];
        public List<long> AttemptsBegun { get; } = [];

        public Dictionary<long, Guid> Recipients { get; } = [];

        public Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(IReadOnlyCollection<Guid> runningSinks, IReadOnlyCollection<Guid> busySinks,
            int maxPerSink = 20, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AlertDeliveryOutboxRow>>(Claimable);

        public Task<Guid> RecipientAsync(long userNotificationId, CancellationToken cancellationToken = default)
            => Task.FromResult(Recipients[userNotificationId]);

        public Task<int?> BeginAttemptAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
        {
            if (NotPending.Contains(id)) return Task.FromResult<int?>(null);
            AttemptsBegun.Add(id);
            return Task.FromResult<int?>(Claimable.Single(x => x.Id == id).Attempts + 1);
        }

        public Task<bool> MarkSentAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
        {
            if (ThrowOnSentFor == id) throw new InvalidOperationException("database down");
            return Record("Sent", id, claimToken, null);
        }

        public Task<bool> RescheduleAsync(long id, Guid claimToken, TimeSpan delay, Exception reason, CancellationToken cancellationToken = default)
            => Record($"Reschedule:{delay.TotalSeconds:0}", id, claimToken, AlertDeliveryRetryPolicy.FormatError(reason));

        public Task<bool> MarkFailedAsync(long id, Guid claimToken, string error, CancellationToken cancellationToken = default)
            => Record("Failed", id, claimToken, error);

        public Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
            => Record("Skipped", id, claimToken, null);

        public Task<int> PurgeAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        private Task<bool> Record(string kind, long id, Guid token, string? error)
        {
            Outcomes.Add((kind, id, token, error));
            return Task.FromResult(true);
        }
    }
}

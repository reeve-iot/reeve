using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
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

    private readonly TestOwnedContext _owner = new("alert-delivery");
    private readonly FakeOutbox _outbox = new();
    private readonly FakeRecheck _recheck = new();
    private readonly INotificationSink _sink = Substitute.For<INotificationSink>();
    private readonly Dictionary<Guid, INotificationSink?> _running = new();

    private AlertDeliveryDispatcher Dispatcher()
    {
        var resolver = Substitute.For<IAlertNotificationSinkResolver>();
        resolver.Resolve(Arg.Any<Guid>()).Returns(call => _running.GetValueOrDefault(call.Arg<Guid>()));
        return new AlertDeliveryDispatcher(_outbox, _recheck, resolver, NullLogger<AlertDeliveryDispatcher>.Instance);
    }

    private AlertDeliveryOutboxRow Row(long id, int attempts = 0, Guid? sink = null)
    {
        var row = new AlertDeliveryOutboxRow
        {
            Id = id, AlertId = Guid.NewGuid(), Fingerprint = "fp" + id, Occurrence = 1, Severity = IssueSeverity.Error,
            SinkInstanceId = sink ?? SinkId, Title = "Title " + id, Message = "Message " + id, Level = "error",
            State = "Pending", Attempts = attempts, ClaimToken = Guid.NewGuid(),
        };
        _outbox.Claimable.Add(row);
        return row;
    }

    [Fact]
    public async Task A_row_is_sent_with_its_title_message_and_level_and_no_user_then_marked_sent()
    {
        var row = Row(1);
        _running[SinkId] = _sink;

        var claimed = await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        claimed.Should().Be(1);
        await _sink.Received(1).SendNotificationAsync("Title 1", "Message 1", "error", null, Arg.Any<CancellationToken>());
        _outbox.Outcomes.Should().ContainSingle().Which.Should().Be(("Sent", row.Id, row.ClaimToken, (string?)null));
    }

    [Fact]
    public async Task A_send_is_asked_of_the_tenure_and_a_refusal_sends_nothing_and_settles_nothing()
    {
        Row(1);
        _running[SinkId] = _sink;
        _owner.Revoke();

        var pass = () => Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        await _sink.DidNotReceiveWithAnyArgs().SendNotificationAsync(default!, default!, default!, default, default);
        _outbox.Outcomes.Should().BeEmpty("a refused check is not a sink failure; the claim expires and the next owner sends the row");
    }

    [Fact]
    public async Task A_stop_that_begins_between_two_rows_stops_the_pass_before_the_second_send()
    {
        Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _owner.OnCheck = check => { if (check == 2) throw new OwnershipLostException(); };

        var pass = () => Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        await _sink.Received(1).SendNotificationAsync("Title 1", "Message 1", "error", null, Arg.Any<CancellationToken>());
        _outbox.Outcomes.Should().ContainSingle().Which.Kind.Should().Be("Sent");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_failing_send_is_rescheduled_with_the_attempt_it_failed_on(int attempts)
    {
        Row(1, attempts - 1);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new HttpRequestException("down")));

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Should().ContainSingle().Which.Kind.Should().Be($"Reschedule:{attempts}");
    }

    [Fact]
    public async Task The_fifth_failed_attempt_ends_in_failed_with_the_exception_recorded()
    {
        Row(1, 4);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new HttpRequestException("down")));

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Should().ContainSingle().Which.Should().Match<(string Kind, long Id, Guid? Token, string? Error)>(
            o => o.Kind == "Failed" && o.Error!.Contains("HttpRequestException") && o.Error.Contains("down"));
    }

    [Fact]
    public async Task A_sink_that_is_not_running_is_rescheduled_and_fails_on_the_last_attempt()
    {
        Row(1, 1);
        Row(2, 4);

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Select(o => o.Kind).Should().Equal("Reschedule:2", "Failed");
        _outbox.Outcomes[1].Error.Should().Contain(nameof(SinkNotRunningException));
    }

    [Fact]
    public async Task A_row_suppressed_or_deselected_at_dispatch_is_skipped_without_a_send()
    {
        var skipped = Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _recheck.Skip.Add(skipped.Id);

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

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

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Reschedule:1", 1L), ("Sent", 2L));
    }

    [Fact]
    public async Task A_row_whose_outcome_cannot_be_written_does_not_stop_the_next()
    {
        Row(1);
        Row(2);
        _running[SinkId] = _sink;
        _outbox.ThrowOnSentFor = 1;

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Select(o => (o.Kind, o.Id)).Should().Equal(("Sent", 2L));
    }

    [Fact]
    public async Task A_sink_cancellation_that_is_not_the_pass_cancelling_counts_as_a_failure()
    {
        Row(1);
        _running[SinkId] = _sink;
        _sink.SendNotificationAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new OperationCanceledException()));

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        _outbox.Outcomes.Should().ContainSingle().Which.Kind.Should().Be("Reschedule:1");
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

        var pass = () => Dispatcher().RunOnceAsync(Now, _owner, leadership.Token);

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

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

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

        await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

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

        var pass = () => Dispatcher().RunOnceAsync(Now, _owner, leadership.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        _outbox.AttemptsBegun.Should().Equal(2L);
    }

    [Fact]
    public async Task An_empty_claim_sends_nothing_and_skips_the_recheck()
    {
        var claimed = await Dispatcher().RunOnceAsync(Now, _owner, CancellationToken.None);

        claimed.Should().Be(0);
        _recheck.Calls.Should().Be(0);
    }

    private sealed class FakeRecheck : IAlertDeliveryRecheck
    {
        public HashSet<long> Skip { get; } = [];
        public int Calls { get; private set; }

        public Task<IReadOnlySet<long>> RowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Calls++;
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

        public Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(int max = 20, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AlertDeliveryOutboxRow>>(Claimable.Take(max).ToList());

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

        public Task<bool> RescheduleAsync(long id, Guid claimToken, int attempts, CancellationToken cancellationToken = default)
            => Record($"Reschedule:{attempts}", id, claimToken, null);

        public Task<bool> MarkFailedAsync(long id, Guid claimToken, Exception exception, CancellationToken cancellationToken = default)
            => Record("Failed", id, claimToken, AlertDeliveryRetryPolicy.FormatError(exception));

        public Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
            => Record("Skipped", id, claimToken, null);

        public Task<int> PurgeCompletedAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        private Task<bool> Record(string kind, long id, Guid token, string? error)
        {
            Outcomes.Add((kind, id, token, error));
            return Task.FromResult(true);
        }
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class HistoryWriterTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider time = new(At);
    private readonly TelemetryLastValues lastValues = new();
    private readonly FakeHistoryStore store = new();
    private readonly HistoryWriter writer;

    public HistoryWriterTests() =>
        writer = new HistoryWriter(store, lastValues, time, NullLogger<HistoryWriter>.Instance);

    public void Dispose() => writer.Dispose();

    [Fact]
    public async Task Rows_offered_within_a_second_are_stored_together_when_it_ends()
    {
        var first = Reading("power", 1);
        var second = Reading("power", 2);
        Offer(first);
        time.Advance(Second / 2);
        Offer(second);
        store.Batches.Should().BeEmpty();

        time.Advance(Second / 2);
        await writer.Writing;

        store.Batches.Should().ContainSingle().Which.Should().Equal(first, second);
    }

    [Fact]
    public async Task Nothing_is_written_while_nothing_is_offered()
    {
        Offer(Reading("power", 1));
        time.Advance(Second);
        await writer.Writing;

        time.Advance(TimeSpan.FromMinutes(10));
        await writer.Writing;

        store.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task Rows_offered_during_a_pass_are_stored_a_second_after_it()
    {
        var late = Reading("power", 2);
        var pass = store.Hold();
        Offer(Reading("power", 1));
        time.Advance(Second);
        Offer(late);
        pass.SetResult();
        await writer.Writing;
        store.Batches.Should().HaveCount(1);

        time.Advance(Second);
        await writer.Writing;

        store.Batches.Should().HaveCount(2);
        store.Batches[1].Should().Equal(late);
    }

    [Fact]
    public async Task A_long_list_is_stored_in_statements_of_bounded_size_within_one_pass()
    {
        Offer([.. Enumerable.Range(0, HistoryWriter.RowsPerStatement + 1).Select(value => Reading("power", value))]);
        time.Advance(Second);
        await writer.Writing;

        store.Batches.Select(batch => batch.Length).Should().Equal(HistoryWriter.RowsPerStatement, 1);
    }

    [Fact]
    public async Task Rows_the_database_did_not_take_are_stored_in_order_once_it_answers_again()
    {
        var first = Reading("power", 1);
        var second = Reading("power", 2);
        store.Failure = _ => new NpgsqlException("The connection is gone.");
        Offer(first);
        time.Advance(Second);
        await writer.Writing;
        Offer(second);
        store.Failure = null;

        time.Advance(Second);
        await writer.Writing;

        store.Batches.Should().ContainSingle().Which.Should().Equal(first, second);
    }

    [Fact]
    public async Task A_row_the_database_rejects_is_dropped_alone_and_its_source_is_stored_again_with_the_next_reading()
    {
        var bad = Reading("power", 3);
        HistoryRow[] good = [Reading("power", 1), Reading("power", 2), new HistoryRow.Change(StateEvent()), Reading("power", 4)];
        store.Failure = rows => rows.Contains(bad) ? new PostgresException("numeric value out of range", "ERROR", "ERROR", "22003") : null;
        Offer([good[0], good[1], bad, good[2], good[3]]);

        time.Advance(Second);
        await writer.Writing;

        store.Batches.SelectMany(batch => batch).Should().Equal(good);
        Known(bad).Should().BeFalse();
        good.OfType<HistoryRow.Reading>().Should().OnlyContain(row => Known(row));

        time.Advance(Second);
        await writer.Writing;
        store.Batches.SelectMany(batch => batch).Should().Equal(good, "the rejected row is not tried again");
    }

    [Fact]
    public async Task Rows_over_the_bound_are_refused_and_do_not_count_as_stored()
    {
        store.Failure = _ => new NpgsqlException("The connection is gone.");
        Offer([.. Enumerable.Range(0, HistoryWriter.MaxRows).Select(value => Reading("power", value))]);
        var refused = Reading("power", 1);

        Offer(refused);

        Known(refused).Should().BeFalse("its next reading must be stored even when the value is the same");
        store.Failure = null;
        time.Advance(Second);
        await writer.Writing;
        store.Batches.Sum(batch => batch.Length).Should().Be(HistoryWriter.MaxRows);

        Offer(refused);
        Known(refused).Should().BeTrue();
    }

    [Fact]
    public async Task A_stop_stores_what_is_held_without_waiting_for_the_second()
    {
        var row = Reading("power", 1);
        Offer(row);

        await writer.AfterSiloStopAsync(CancellationToken.None);

        store.Batches.Should().ContainSingle().Which.Should().Equal(row);
    }

    [Fact]
    public async Task A_stop_stores_what_arrived_during_the_pass_it_waited_for()
    {
        var late = Reading("power", 2);
        var pass = store.Hold();
        Offer(Reading("power", 1));
        time.Advance(Second);
        Offer(late);

        var stop = writer.AfterSiloStopAsync(CancellationToken.None);
        pass.SetResult();
        await stop;

        store.Batches.Should().HaveCount(2);
        store.Batches[1].Should().Equal(late);
    }

    [Fact]
    public async Task A_stop_during_an_outage_ends()
    {
        store.Failure = _ => new NpgsqlException("The connection is gone.");
        Offer(Reading("power", 1));

        await writer.AfterSiloStopAsync(CancellationToken.None);

        store.Batches.Should().BeEmpty();
    }

    private static HistoryRow.Reading Reading(string metric, double value)
    {
        var source = Guid.NewGuid();
        return new HistoryRow.Reading(
            new TelemetrySeriesKey(source, metric),
            new TelemetrySample(Guid.NewGuid(), Guid.NewGuid(), At.AddMilliseconds(value), metric, value, null, null, "watt", "normal"));
    }

    private static DeviceStateEvent StateEvent() =>
        new(Guid.NewGuid(), Guid.NewGuid(), At, "light.isOn", "false", "true", "test");

    private void Offer(params HistoryRow[] rows) =>
        writer.Offer(rows, rows.OfType<HistoryRow.Reading>().ToDictionary(
            row => row.Series, row => new TelemetryLastValue($"n:{row.Sample.NumericValue}", row.Sample.RecordedAtUtc)));

    private bool Known(HistoryRow.Reading row) => lastValues.Read([row.Series]).ContainsKey(row.Series);

    private sealed class FakeHistoryStore : IHistoryStore
    {
        private TaskCompletionSource? held;

        public List<HistoryRow[]> Batches { get; } = [];

        public Func<IReadOnlyList<HistoryRow>, Exception?>? Failure { get; set; }

        public TaskCompletionSource Hold() => held = new TaskCompletionSource();

        public async Task AppendAsync(IReadOnlyList<HistoryRow> rows, CancellationToken cancellationToken)
        {
            if (held is { } pass)
            {
                held = null;
                await pass.Task;
            }

            if (Failure?.Invoke(rows) is { } failure)
            {
                throw failure;
            }

            Batches.Add([.. rows]);
        }
    }
}

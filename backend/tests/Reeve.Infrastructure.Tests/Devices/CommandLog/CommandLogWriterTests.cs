using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.CommandLog;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.CommandLog;

public sealed class CommandLogWriterTests
{
    private readonly RecordingCommandLogStore store = new();
    private readonly FakeTimeProvider time = new();
    private readonly MessageLog log = new();

    private CommandLogWriter Writer() => new(store, time, log);

    private static DeviceCommandLog Row() => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "on", "[]", CommandExecutionStatus.Accepted, DateTimeOffset.UnixEpoch);

    private void Advance(double seconds = 1) => time.Advance(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void Rows_are_stored_together_one_second_after_the_first_one()
    {
        using var writer = Writer();
        var first = Row();
        var second = Row();

        writer.Add(first);
        Advance(0.6);
        writer.Add(second);
        store.Batches.Should().BeEmpty();
        Advance(0.4);

        store.Batches.Should().ContainSingle().Which.Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public void No_pass_runs_while_nothing_waits()
    {
        using var writer = Writer();
        Advance(60);
        writer.Add(Row());
        Advance();

        Advance(60);

        store.Batches.Should().ContainSingle();
    }

    [Fact]
    public void A_failed_store_keeps_the_rows_and_the_next_pass_stores_them_reporting_once()
    {
        using var writer = Writer();
        var row = Row();
        store.Storing = _ => Task.FromException(new InvalidOperationException("no database"));
        writer.Add(row);
        Advance();
        Advance();
        store.Storing = null;

        Advance();

        store.Rows.Select(stored => stored.Id).Should().Equal(row.Id);
        store.Batches.Should().HaveCount(3);
        log.At(LogLevel.Warning).Should().ContainSingle();
        log.At(LogLevel.Information).Should().ContainSingle();
    }

    [Fact]
    public void A_row_the_database_rejects_is_dropped_and_named_and_the_others_are_stored()
    {
        using var writer = Writer();
        var first = Row();
        var rejected = Row();
        var last = Row();
        store.Storing = batch => batch.Any(row => row.Id == rejected.Id)
            ? Task.FromException(new PostgresException("rejected", "ERROR", "ERROR", "22P02"))
            : Task.CompletedTask;
        writer.Add(first);
        writer.Add(rejected);
        writer.Add(last);

        Advance();

        store.Rows.Select(row => row.Id).Should().Equal(first.Id, last.Id);
        log.At(LogLevel.Warning).Should().ContainSingle()
            .Which.Should().Contain(rejected.Id.ToString()).And.Contain(rejected.LogicalDeviceId.ToString());
        Advance(60);
        store.Batches.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_full_queue_refuses_new_rows_and_each_pass_reports_how_many()
    {
        using var writer = Writer();
        var held = new TaskCompletionSource();
        store.Storing = _ => held.Task;
        var first = Row();
        writer.Add(first);
        Advance();
        for (var added = 1; added < CommandLogWriter.Capacity; added++)
        {
            writer.Add(Row());
        }

        var refused = Row();
        writer.Add(refused);
        writer.Add(Row());
        store.Storing = null;
        held.SetResult();
        await writer.FlushAsync(CancellationToken.None);

        store.Rows.Should().HaveCount(CommandLogWriter.Capacity);
        store.Rows.Should().NotContain(row => row.Id == refused.Id);
        log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("2");
    }

    [Fact]
    public async Task The_stop_stores_what_still_waits()
    {
        using var writer = Writer();
        var row = Row();
        writer.Add(row);

        await writer.AfterSiloStopAsync(CancellationToken.None);

        store.Rows.Select(stored => stored.Id).Should().Equal(row.Id);
    }

    [Fact]
    public async Task The_stop_says_how_many_rows_are_lost_when_they_cannot_be_stored()
    {
        using var writer = Writer();
        store.Storing = _ => Task.FromException(new InvalidOperationException("no database"));
        writer.Add(Row());
        writer.Add(Row());

        await writer.AfterSiloStopAsync(CancellationToken.None);

        log.At(LogLevel.Warning).Should().Contain(message => message.Contains("2 command log", StringComparison.Ordinal));
    }

    private sealed class MessageLog : ILogger<CommandLogWriter>
    {
        private readonly List<(LogLevel Level, string Message)> messages = [];

        public IEnumerable<string> At(LogLevel level) =>
            messages.Where(entry => entry.Level == level).Select(entry => entry.Message).ToArray();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            messages.Add((logLevel, formatter(state, exception)));
    }
}

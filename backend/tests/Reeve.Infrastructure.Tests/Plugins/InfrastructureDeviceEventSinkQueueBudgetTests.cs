using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkQueueBudgetTests
{
    [Fact]
    public async Task Over_budget_queue_drops_oldest_items_and_recovers_latest_state_for_each_source()
    {
        await using var fixture = CreateFixture(sinkLimit: 80, processLimit: 80, overhead: 10);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        var processed = new ConcurrentQueue<(string Source, int Value, bool StateOnly)>();
        var latest = new Dictionary<string, int>();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, stateOnly) =>
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            processed.Enqueue((source, document.RootElement.GetProperty("v").GetInt32(), stateOnly));
            var values = processed.ToArray();
            if (latest.All(pair => values.Any(value => value.Source == pair.Key && value.Value == pair.Value)))
                recovered.TrySetResult();
        };

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;

        for (var i = 0; i < 50; i++)
        {
            var source = $"source-{i % 8}";
            var value = i;
            latest[source] = value;
            await fixture.Sink.DeviceStateChangedAsync(source, State(value), CancellationToken.None);
        }

        fixture.Sink.QueuedStateBytes.Should().BeLessThanOrEqualTo(80);
        fixture.Sink.DroppedUpdateCount.Should().Be(46);
        gate.Release();
        await fixture.Sink.DeviceStateChangedAsync("flush", State(0), CancellationToken.None);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (var (source, expected) in latest)
        {
            var values = processed.Where(x => x.Source == source).Select(x => x.Value).ToArray();
            values.Should().NotBeEmpty();
            values[^1].Should().Be(expected);
            values.Should().BeInAscendingOrder();
            var sourceNumber = int.Parse(source.AsSpan("source-".Length));
            if (sourceNumber is >= 2 and <= 5)
                processed.Should().Contain(x => x.Source == source && x.Value == expected && x.StateOnly);
        }
    }

    [Fact]
    public async Task Under_budget_updates_are_queued_without_drops()
    {
        await using var fixture = CreateFixture(sinkLimit: 256, processLimit: 256, overhead: 10);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("one", State(1), CancellationToken.None);
        await fixture.Sink.DeviceStateChangedAsync("two", State(2), CancellationToken.None);

        fixture.Sink.QueuedStateBytes.Should().BeGreaterThan(0);
        fixture.Sink.DroppedUpdateCount.Should().Be(0);
        var seen = new ConcurrentDictionary<string, byte>();
        var queuedProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, _) =>
        {
            seen[source] = 0;
            if (seen.ContainsKey("one") && seen.ContainsKey("two")) queuedProcessed.TrySetResult();
        };
        gate.Release();
        await fixture.Sink.DeviceStateChangedAsync("flush", State(3), CancellationToken.None);
        await queuedProcessed.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Per_sink_budget_limits_its_queue_when_process_budget_has_room()
    {
        await using var fixture = CreateFixture(sinkLimit: 80, processLimit: 1000, overhead: 10);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        for (var i = 0; i < 10; i++) await fixture.Sink.DeviceStateChangedAsync($"source-{i}", State(i), CancellationToken.None);
        fixture.Sink.QueuedStateBytes.Should().BeLessThanOrEqualTo(80);
        fixture.Sink.DroppedUpdateCount.Should().BeGreaterThan(0);
        gate.Release();
    }

    [Fact]
    public async Task Disposing_sink_returns_its_queued_state_to_the_process_budget()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var budget = fixture.Provider.GetRequiredService<DeviceIngestQueueBudget>();
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("queued", State(1), CancellationToken.None);
        fixture.Sink.QueuedStateBytes.Should().BeGreaterThan(0);
        await fixture.StopAsync();
        budget.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task Disposing_a_sink_first_writes_the_states_that_wait()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        var processed = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, _) => processed.Enqueue(source);
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("waiting", State(1), CancellationToken.None);

        var disposed = fixture.Sink.DisposeAsync().AsTask();
        var early = disposed.IsCompleted;
        gate.Release();
        await disposed.WaitAsync(TimeSpan.FromSeconds(30));

        early.Should().BeFalse();
        processed.Should().Contain("waiting");
    }

    [Fact]
    public async Task Disposing_a_sink_gives_the_states_that_wait_no_more_than_the_bound()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        await fixture.Sink.DeviceStateChangedAsync("stuck", State(0), CancellationToken.None);
        await gate.Entered.Task;

        await fixture.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));

        fixture.Logged(LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task Sequence_tracking_is_pruned_after_state_is_processed()
    {
        await using var fixture = CreateFixture(sinkLimit: 1024 * 1024, processLimit: 1024 * 1024, overhead: 10);
        var processed = new ConcurrentBag<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, _) => processed.Add(source);
        for (var i = 0; i < 250; i++) await fixture.Sink.DeviceStateChangedAsync($"rotating-{i}", State(i), CancellationToken.None);
        await WaitUntilAsync(() => processed.Count >= 250);
        fixture.Sink.LatestStateSequenceCount.Should().BeLessThan(250);
    }

    [Fact]
    public async Task Dropped_latest_state_is_replayed_after_the_queue_drains_without_another_report()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: 10);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        var gateB = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = gateB.WaitAsync;
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Sink.ProcessedStateUpdateObserver = (source, _, _) => { if (source == "quiet") replayed.TrySetResult(); };
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await gateB.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);
        await second.Sink.DeviceStateChangedAsync("quiet", State(7), CancellationToken.None);
        gateB.Release();
        await replayed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gateA.Release();
    }

    private static PostgresException Poison() => new("invalid input", "ERROR", "ERROR", PostgresErrorCodes.UntranslatableCharacter);

    private static NpgsqlException Outage() => new("connection lost", new System.Net.Sockets.SocketException());

    [Fact]
    public async Task A_failed_batch_does_not_lose_the_newest_state_of_each_source()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        var calls = 0;
        fixture.Sink.BeforeProcessBatchAsync = async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) await gate.WaitAsync(token);
            else if (call == 2) throw Outage();
        };
        var applied = new ConcurrentQueue<(string Source, string Json, bool StateOnly)>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, stateOnly) => applied.Enqueue((source, json, stateOnly));

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("quiet", State(1), CancellationToken.None);
        await fixture.Sink.DeviceStateChangedAsync("quiet", State(2), CancellationToken.None);
        await fixture.Sink.DeviceStateChangedAsync("other", State(3), CancellationToken.None);
        gate.Release();
        await fixture.RunRetriesAsync(failedPasses: 1);

        await WaitUntilAsync(() => applied.Any(x => x.Source == "quiet") && applied.Any(x => x.Source == "other"));
        await WaitUntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);
        applied.Where(x => x.Source != "prime").Should().BeEquivalentTo(
            [("quiet", State(2), true), ("other", State(3), true)]);
        fixture.Sink.DroppedUpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_batch_does_not_replace_a_newer_state_that_misses_the_retry_pass()
    {
        await using var fixture = CreateFixture(sinkLimit: 1024 * 1024, processLimit: 1024 * 1024, overhead: 10);
        var gate = new ProcessGate();
        var calls = 0;
        fixture.Sink.BeforeProcessBatchAsync = async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) await gate.WaitAsync(token);
            else if (call == 2)
            {
                for (var i = 0; i < 50; i++) await fixture.Sink.DeviceStateChangedAsync($"filler-{i}", State(i), CancellationToken.None);
                await fixture.Sink.DeviceStateChangedAsync("quiet", State(9), CancellationToken.None);
                throw Outage();
            }
        };
        var applied = new ConcurrentQueue<(string Source, string Json)>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, _) => applied.Enqueue((source, json));

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("quiet", State(1), CancellationToken.None);
        gate.Release();
        await fixture.RunRetriesAsync(failedPasses: 1);

        await WaitUntilAsync(() => applied.Any(x => x.Source == "quiet"));
        await WaitUntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);
        applied.Should().NotContain(x => x.Source == "quiet" && x.Json == State(1));
        applied.Where(x => x.Source == "quiet").Select(x => x.Json).Should().Equal(State(9));
    }

    [Fact]
    public async Task A_store_outage_longer_than_any_retry_budget_keeps_the_newest_state()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        var calls = 0;
        fixture.Sink.BeforeProcessBatchAsync = async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) await gate.WaitAsync(token);
            else if (call <= 7) throw call % 2 == 0 ? Outage() : new TimeoutException("command timeout");
        };
        var applied = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, _) => { if (source == "quiet") applied.Enqueue(json); };

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("quiet", State(5), CancellationToken.None);
        gate.Release();
        await fixture.RunRetriesAsync(failedPasses: 6);

        await WaitUntilAsync(() => !applied.IsEmpty && fixture.Logged(LogLevel.Information) > 0);
        applied.Should().Equal(State(5));
        fixture.Sink.DroppedUpdateCount.Should().Be(0);
        fixture.Logged(LogLevel.Error).Should().Be(1, "an outage logs its start, not every second");
        fixture.Logged(LogLevel.Information).Should().Be(1, "and its end");
    }

    [Fact]
    public async Task A_state_that_fails_with_bad_data_is_retried_three_times_then_dropped_and_counted()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        var calls = 0;
        fixture.Sink.BeforeProcessBatchAsync = async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) await gate.WaitAsync(token);
            else if (call <= 1 + 4) throw Poison();
        };
        var applied = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, _) => applied.Enqueue(source);

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("poison", State(1), CancellationToken.None);
        gate.Release();
        await fixture.RunRetriesAsync(failedPasses: 4);
        fixture.Sink.DroppedUpdateCount.Should().Be(1);

        applied.Clear();
        await fixture.Sink.DeviceStateChangedAsync("ok", State(2), CancellationToken.None);
        await WaitUntilAsync(() => applied.Contains("ok"));
        Volatile.Read(ref calls).Should().Be(1 + 4 + 1, "the prime batch, the failed batch, three retries of its state and the later pass");
        applied.Should().Equal("ok");
        fixture.Sink.DroppedUpdateCount.Should().Be(1);
    }

    [Fact]
    public async Task A_successful_pass_clears_a_sources_count_of_bad_data_failures()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var gate = new ProcessGate();
        var calls = 0;
        var failing = new HashSet<int> { 2, 3, 4, 6, 7, 8 };
        fixture.Sink.BeforeProcessBatchAsync = async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) await gate.WaitAsync(token);
            else if (failing.Contains(call)) throw Poison();
        };
        var applied = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, _) => { if (source == "x") applied.Enqueue(json); };

        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("x", State(1), CancellationToken.None);
        gate.Release();
        await fixture.RunRetriesAsync(failedPasses: 3);
        await WaitUntilAsync(() => applied.Contains(State(1)));
        await WaitUntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);

        await fixture.Sink.DeviceStateChangedAsync("x", State(2), CancellationToken.None);
        await fixture.RunRetriesAsync(failedPasses: 3, alreadyRun: 3);

        await WaitUntilAsync(() => applied.Contains(State(2)));
        fixture.Sink.DroppedUpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task A_state_that_fails_with_an_unrecognised_error_is_dropped_once_and_does_not_block_other_sources()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var calls = 0;
        fixture.Sink.BeforeProcessBatchAsync = _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; };
        var applied = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, _) =>
        {
            if (source == "nan") throw new ArgumentException(".NET number values such as positive and negative infinity cannot be written as valid JSON.");
            applied.Enqueue(json);
        };

        await fixture.Sink.DeviceStateChangedAsync("nan", State(1), CancellationToken.None);
        await fixture.RunRetriesAsync(failedPasses: 4);
        fixture.Sink.DroppedUpdateCount.Should().Be(1);

        await fixture.Sink.DeviceStateChangedAsync("ok", State(2), CancellationToken.None);
        await WaitUntilAsync(() => applied.Contains(State(2)));
        Volatile.Read(ref calls).Should().Be(4 + 1, "the failed batch, three retries of its state and the later pass");
        fixture.Sink.DroppedUpdateCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_history_was_handed_over_does_not_apply_the_batch_again(bool storeSideError)
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10);
        var applied = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, json, _) => { if (source == "quiet") applied.Enqueue(json); };
        fixture.Sink.AfterHistoryHandedOverAsync = _ => throw (storeSideError ? Outage() : new InvalidOperationException("push failed"));

        await fixture.Sink.DeviceStateChangedAsync("quiet", State(1), CancellationToken.None);
        await fixture.RunRetriesAsync(failedPasses: 1);

        await fixture.Sink.DeviceStateChangedAsync("other", State(2), CancellationToken.None);
        await fixture.Clock.WaitForTimersAsync(2);

        applied.Should().Equal(State(1));
        await WaitUntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);
        fixture.Sink.DroppedUpdateCount.Should().Be(0);
    }

    public static TheoryData<Exception, bool> Failures => new()
    {
        { Outage(), true },
        { new TimeoutException("command timeout"), true },
        { new System.IO.IOException("broken pipe"), true },
        { new OperationCanceledException("command cancelled"), true },
        { new PostgresException("shutting down", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown), true },
        { new PostgresException("read-only", "ERROR", "ERROR", "25006"), true },
        { new DbUpdateException("save failed", Outage()), true },
        { new AggregateException(Outage()), true },
        { Poison(), false },
        { new PostgresException("fk", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation), false },
        { new DbUpdateException("save failed", Poison()), false },
        { new InvalidOperationException("bug"), false },
        { new ArgumentException("NaN"), false },
        { new PostgresException("no table", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable), false },
        { new NpgsqlException("outage reported with bad data", Poison()), false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Only_a_store_that_cannot_be_reached_is_waited_out(Exception error, bool waitsOut) =>
        DeviceIngestQueue.IsTransientStoreFailure(error, CancellationToken.None).Should().Be(waitsOut);

    [Fact]
    public void Any_failure_during_shutdown_is_not_counted() =>
        DeviceIngestQueue.IsTransientStoreFailure(new ArgumentException("x"), new CancellationToken(true)).Should().BeTrue();

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan? within = null)
    {
        try { await Spin.UntilAsync(predicate, within); }
        catch (TimeoutException) { }
        predicate().Should().BeTrue();
    }

    [Fact]
    public async Task Shared_process_budget_bounds_queues_from_two_sinks()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: 10);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var firstGate = new ProcessGate();
        var secondGate = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = firstGate.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = secondGate.WaitAsync;

        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await firstGate.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await secondGate.Entered.Task;
        for (var i = 0; i < 3; i++)
            await first.Sink.DeviceStateChangedAsync($"a-{i}", State(i), CancellationToken.None);
        for (var i = 0; i < 3; i++)
            await second.Sink.DeviceStateChangedAsync($"b-{i}", State(i), CancellationToken.None);

        (first.Sink.QueuedStateBytes + second.Sink.QueuedStateBytes).Should().BeLessThanOrEqualTo(80);
        second.Sink.DroppedUpdateCount.Should().BeGreaterThan(first.Sink.DroppedUpdateCount);
        firstGate.Release();
        secondGate.Release();
    }

    private const int Overhead = 10;
    private const int StateItemBytes = 7 + Overhead;
    private const int FeedItemBytes = 20;
    private const int FullBudget = 5 * StateItemBytes;

    [Fact]
    public async Task Disposing_sink_mid_window_returns_the_updates_it_already_took_off_the_queue()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead, batchWindow: TimeSpan.FromMinutes(1));
        var budget = fixture.Provider.GetRequiredService<DeviceIngestQueueBudget>();
        await fixture.Sink.DeviceStateChangedAsync("taken", State(1), CancellationToken.None);
        await WaitUntilAsync(() => fixture.Sink.UnreadStateUpdateCount == 0);
        budget.ReservedBytes.Should().BeGreaterThan(0);

        await fixture.StopAsync();

        budget.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task An_ending_sink_announces_what_still_waits_in_the_feed_queue()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var gate = new ProcessGate();
        var published = new ConcurrentQueue<string>();
        fixture.Sink.EnqueueFeedPublishForTest("running", gate.WaitAsync, FeedItemBytes);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Sink.EnqueueFeedPublishForTest("last", _ => { published.Enqueue("last"); return Task.CompletedTask; }, FeedItemBytes);

        var stopped = fixture.Sink.DisposeAsync().AsTask();
        gate.Release();
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));

        published.Should().Equal("last");
        fixture.Logged(LogLevel.Warning).Should().Be(0);
    }

    [Fact]
    public async Task An_ending_sink_sends_the_live_updates_that_still_wait()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var gate = new ProcessGate();
        var sent = new ConcurrentQueue<string>();
        fixture.Sink.EnqueueRealtimePushForTest(gate.WaitAsync, 1);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Sink.EnqueueRealtimePushForTest(_ => { sent.Enqueue("last"); return Task.CompletedTask; }, 1);

        var stopped = fixture.Sink.DisposeAsync().AsTask();
        gate.Release();
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));

        sent.Should().Equal("last");
        fixture.Logged(LogLevel.Warning).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ending_sink_waits_for_a_subscriber_or_a_live_update_that_never_ends_until_the_bound_and_warns_once(bool subscriber)
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var gate = new ProcessGate();
        if (subscriber)
        {
            fixture.Sink.EnqueueFeedPublishForTest("running", gate.WaitAsync, FeedItemBytes);
        }
        else
        {
            fixture.Sink.EnqueueRealtimePushForTest(gate.WaitAsync, 1);
        }

        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var stopped = fixture.Sink.DisposeAsync().AsTask();
        fixture.Clock.Advance(InfrastructureDeviceEventSink.EndingBound);
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Logged(LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task Disposing_sink_returns_feed_publishes_still_queued_to_the_process_budget()
    {
        await using var first = CreateFixture(FullBudget, FullBudget, Overhead);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Sink.EnqueueFeedPublishForTest("running", async ct =>
        {
            running.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, FeedItemBytes);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 3; i++) first.Sink.EnqueueFeedPublishForTest($"waiting-{i}", _ => Task.CompletedTask, FeedItemBytes);
        first.Sink.QueuedFeedBytes.Should().Be(4 * FeedItemBytes);

        await first.StopAsync();

        await AssertFullProcessBudgetIsAvailableAsync(first.Provider);
    }

    [Fact]
    public async Task Disposing_sink_returns_the_feed_publish_that_was_running_when_it_stopped()
    {
        await using var first = CreateFixture(FullBudget, FullBudget, Overhead);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Sink.EnqueueFeedPublishForTest("running", async ct =>
        {
            running.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, FeedItemBytes);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await first.StopAsync();

        await AssertFullProcessBudgetIsAvailableAsync(first.Provider);
    }

    [Fact]
    public async Task Processed_updates_give_their_bytes_back_to_the_process_budget()
    {
        await using var first = CreateFixture(FullBudget, FullBudget, Overhead);
        var processed = new ConcurrentBag<string>();
        first.Sink.ProcessedStateUpdateObserver = (source, _, _) => processed.Add(source);
        for (var i = 0; i < 3; i++)
        {
            await first.Sink.DeviceStateChangedAsync($"source-{i}", State(i), CancellationToken.None);
            await WaitUntilAsync(() => processed.Contains($"source-{i}"));
        }

        await AssertFullProcessBudgetIsAvailableAsync(first.Provider);
    }

    [Fact]
    public async Task Feed_publishes_count_toward_the_sink_budget_and_the_newest_per_source_still_runs()
    {
        await using var fixture = CreateFixture(3 * FeedItemBytes, 1000, Overhead);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new ConcurrentBag<string>();
        fixture.Sink.EnqueueFeedPublishForTest("source-0", async ct =>
        {
            running.TrySetResult();
            await release.Task.WaitAsync(ct);
            published.Add("source-0");
        }, FeedItemBytes);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        for (var i = 1; i < 6; i++)
        {
            var source = $"source-{i}";
            fixture.Sink.EnqueueFeedPublishForTest(source, _ => { published.Add(source); return Task.CompletedTask; }, FeedItemBytes);
        }

        fixture.Sink.DroppedUpdateCount.Should().BeGreaterThan(0);
        release.TrySetResult();
        await WaitUntilAsync(() => published.Count == 6);
        published.Should().BeEquivalentTo(Enumerable.Range(0, 6).Select(i => $"source-{i}"));
    }

    [Fact]
    public async Task Budget_overflow_drops_the_oldest_item_of_either_queue_so_the_older_state_is_replayed_state_only()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        var processed = new ConcurrentQueue<(string Source, bool StateOnly)>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, stateOnly) => processed.Enqueue((source, stateOnly));
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        fixture.Sink.EnqueueFeedPublishForTest("running", async ct => { running.TrySetResult(); await release.Task.WaitAsync(ct); }, FeedItemBytes);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await fixture.Sink.DeviceStateChangedAsync("oldest", State(1), CancellationToken.None);
        fixture.Sink.EnqueueFeedPublishForTest("newer-feed", _ => Task.CompletedTask, FeedItemBytes);
        for (var i = 0; i < 2; i++) await fixture.Sink.DeviceStateChangedAsync($"filler-{i}", State(i), CancellationToken.None);
        fixture.Sink.DroppedUpdateCount.Should().BeGreaterThan(0);
        gate.Release();
        release.TrySetResult();

        await WaitUntilAsync(() => processed.Any(x => x.Source == "oldest"));
        processed.Should().Contain(x => x.Source == "oldest" && x.StateOnly);
    }

    [Fact]
    public async Task Repeated_drops_to_slots_keep_the_pending_count_exact()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        var gateB = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = gateB.WaitAsync;
        var processed = new ConcurrentBag<string>();
        second.Sink.ProcessedStateUpdateObserver = (source, _, _) => processed.Add(source);
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await gateB.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);

        await second.Sink.DeviceStateChangedAsync("quiet-1", State(1), CancellationToken.None);
        await second.Sink.DeviceStateChangedAsync("quiet-2", State(2), CancellationToken.None);
        gateB.Release();
        await WaitUntilAsync(() => processed.Contains("quiet-1") && processed.Contains("quiet-2"));

        await WaitUntilAsync(() => second.Sink.PendingStateUpdateCount == 0);
        gateA.Release();
    }

    [Fact]
    public async Task An_idle_sink_starved_of_budget_still_writes_the_state_it_had_to_slot()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Sink.ProcessedStateUpdateObserver = (source, _, _) => { if (source == "quiet") written.TrySetResult(); };
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);

        await second.Sink.DeviceStateChangedAsync("quiet", State(7), CancellationToken.None);

        await written.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gateA.Release();
    }

    [Fact]
    public async Task A_feed_enqueue_under_a_full_budget_cannot_strand_a_state_that_went_to_a_slot()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        var gateB = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = gateB.WaitAsync;
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Sink.ProcessedStateUpdateObserver = (source, _, _) => { if (source == "quiet") replayed.TrySetResult(); };
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await gateB.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);
        await second.Sink.DeviceStateChangedAsync("quiet", State(7), CancellationToken.None);
        second.Sink.DroppedUpdateCount.Should().Be(1);

        second.Sink.EnqueueFeedPublishForTest("feed-x", _ => Task.CompletedTask, 30);
        gateB.Release();

        await replayed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gateA.Release();
    }

    [Fact]
    public async Task Evicting_the_last_queued_state_for_a_feed_publish_still_writes_that_state()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, stateOnly) => { if (source == "evicted" && stateOnly) replayed.TrySetResult(); };
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        await fixture.Sink.DeviceStateChangedAsync("evicted", State(1), CancellationToken.None);

        fixture.Sink.EnqueueFeedPublishForTest("feed", _ => Task.CompletedTask, FullBudget);
        gate.Release();

        await replayed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Disposing_a_sink_with_a_pending_wake_completes_and_releases_everything()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var budget = first.Provider.GetRequiredService<DeviceIngestQueueBudget>();
        var gateA = new ProcessGate();
        var gateB = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = gateB.WaitAsync;
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await gateB.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);
        await second.Sink.DeviceStateChangedAsync("quiet", State(7), CancellationToken.None);

        await second.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await first.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        budget.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_feed_publish_slotted_under_a_full_process_budget_is_published_without_another_publish()
    {
        await using var first = CreateFixture(sinkLimit: 200, processLimit: 80, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        for (var i = 0; i < 4; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);

        second.Sink.EnqueueFeedPublishForTest("slotted", _ => { published.TrySetResult(); return Task.CompletedTask; }, 30);

        second.Sink.DroppedUpdateCount.Should().Be(1, "the idle sink had no room, so the publish went to its slot");
        await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gateA.Release();
    }

    [Fact]
    public async Task Disposing_a_sink_whose_loops_are_asleep_completes_promptly_and_releases_everything()
    {
        await using var fixture = CreateFixture(FullBudget, FullBudget, Overhead);
        var budget = fixture.Provider.GetRequiredService<DeviceIngestQueueBudget>();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Sink.EnqueueFeedPublishForTest("once", _ => { ran.TrySetResult(); return Task.CompletedTask; }, FeedItemBytes);
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);
        await Spin.UntilAsync(() => fixture.Sink.ParkedLoopCount == 2, because: "both ingest loops were never asleep");

        await fixture.Sink.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        budget.ReservedBytes.Should().Be(0);
        fixture.Sink.QueuedFeedBytes.Should().Be(0);
        fixture.Sink.QueuedStateBytes.Should().Be(0);
    }

    [Fact]
    public async Task An_oversized_update_is_refused_without_discarding_the_older_state_kept_for_its_source()
    {
        await using var first = CreateFixture(sinkLimit: FullBudget, processLimit: FullBudget, overhead: Overhead);
        await using var second = CreateSinkFixture(first.Provider, ownsProvider: false);
        var gateA = new ProcessGate();
        var gateB = new ProcessGate();
        first.Sink.BeforeProcessBatchAsync = gateA.WaitAsync;
        second.Sink.BeforeProcessBatchAsync = gateB.WaitAsync;
        var written = new ConcurrentQueue<string>();
        second.Sink.ProcessedStateUpdateObserver = (source, json, _) => { if (source == "quiet") written.Enqueue(json); };
        await first.Sink.DeviceStateChangedAsync("prime-a", State(0), CancellationToken.None);
        await gateA.Entered.Task;
        await second.Sink.DeviceStateChangedAsync("prime-b", State(0), CancellationToken.None);
        await gateB.Entered.Task;
        for (var i = 0; i < 5; i++) await first.Sink.DeviceStateChangedAsync($"a{i}", State(i), CancellationToken.None);
        await second.Sink.DeviceStateChangedAsync("quiet", State(7), CancellationToken.None);

        await second.Sink.DeviceStateChangedAsync("quiet", $"{{\"v\":\"{new string('x', FullBudget)}\"}}", CancellationToken.None);
        gateB.Release();

        await WaitUntilAsync(() => !written.IsEmpty);
        written.Should().Equal(State(7));
        gateA.Release();
    }

    private static async Task AssertFullProcessBudgetIsAvailableAsync(ServiceProvider provider)
    {
        await using var second = CreateSinkFixture(provider, ownsProvider: false);
        var gate = new ProcessGate();
        second.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        await second.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;
        for (var i = 0; i < 5; i++) await second.Sink.DeviceStateChangedAsync($"source-{i}", State(i), CancellationToken.None);
        second.Sink.DroppedUpdateCount.Should().Be(0, "a stopped sink holds nothing of the process budget");
        gate.Release();
    }

    [Fact]
    public async Task Realtime_pushes_filling_their_own_budget_never_cost_a_state_update()
    {
        await using var fixture = CreateFixture(sinkLimit: 4096, processLimit: 4096, overhead: 10, realtimeLimit: 4096);
        var gate = new ProcessGate();
        fixture.Sink.BeforeProcessBatchAsync = gate.WaitAsync;
        var processed = new ConcurrentQueue<string>();
        fixture.Sink.ProcessedStateUpdateObserver = (source, _, _) => processed.Enqueue(source);
        var pushRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.Sink.DeviceStateChangedAsync("prime", State(0), CancellationToken.None);
        await gate.Entered.Task;

        for (var i = 0; i < 20; i++) fixture.Sink.EnqueueRealtimePushForTest(_ => pushRelease.Task, 1000);
        var droppedByPushes = fixture.Sink.DroppedUpdateCount;
        droppedByPushes.Should().BeGreaterThan(0);

        await fixture.Sink.DeviceStateChangedAsync("a", State(1), CancellationToken.None);
        await fixture.Sink.DeviceStateChangedAsync("b", State(2), CancellationToken.None);

        fixture.Sink.DroppedUpdateCount.Should().Be(droppedByPushes);
        gate.Release();
        await WaitUntilAsync(() => processed.Contains("a") && processed.Contains("b"));
        pushRelease.SetResult();
    }

    private static string State(int value) => $"{{\"v\":{value}}}";

    private static SinkFixture CreateFixture(long sinkLimit, long processLimit, int overhead, TimeSpan? batchWindow = null, long? realtimeLimit = null)
    {
        var services = new ServiceCollection();
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
        services.AddGateAnnouncementFakes();
        return CreateFixture(services, sinkLimit, processLimit, overhead, batchWindow, realtimeLimit);
    }

    private static SinkFixture CreateFixture(
        IServiceCollection services,
        long sinkLimit,
        long processLimit,
        int overhead,
        TimeSpan? batchWindow = null,
        long? realtimeLimit = null)
    {
        var clock = Substitute.For<ISystemClock>();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<TelemetryLastValues>();
        services.AddHeldHistory();
        services.AddSingleton<Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates>(new Reeve.Tests.Shared.FakeLiveDeviceStates());
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(
            "Host=localhost;Database=unused;Username=unused;Password=unused"));
        var runtime = Substitute.For<IPluginDeviceRuntimeService>();
        runtime.FindByExternalIdAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((PluginDeviceRuntimeResolution?)null);
        services.AddSingleton<IPluginDeviceRuntimeService>(runtime);
        services.AddSingleton<IDeviceRealtimeNotifier>(Substitute.For<IDeviceRealtimeNotifier>());
        services.AddSingleton<IOptions<DeviceIngestOptions>>(Options.Create(new DeviceIngestOptions
        {
            BatchWindow = batchWindow ?? TimeSpan.Zero,
            SinkQueueByteBudget = sinkLimit,
            ProcessQueueByteBudget = processLimit,
            RealtimeProcessQueueByteBudget = realtimeLimit ?? processLimit,
            QueueItemOverheadBytes = overhead,
        }));
        services.AddSingleton(new DeviceIngestQueueBudget());
        services.AddSingleton(new RealtimePushQueueBudget());
        services.AddSingleton(new DeviceIngestViewCache(
            (_, _) => Task.FromResult<DeviceIngestView?>(null),
            clock, new FakeClusterBus(), new DeviceIngestViewPending(), new FakeDeviceView()));
        var provider = services.BuildServiceProvider();
        return CreateSinkFixture(provider, ownsProvider: true);
    }

    private static SinkFixture CreateSinkFixture(ServiceProvider provider, bool ownsProvider)
    {
        var logger = Substitute.For<ILogger<InfrastructureDeviceEventSink>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var clock = new TimerCountingTimeProvider();
        var sink = new InfrastructureDeviceEventSink(
            Guid.NewGuid(), provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(), logger, timeProvider: clock);
        return new SinkFixture(provider, sink, ownsProvider, logger, clock);
    }

    private sealed class SinkFixture(
        ServiceProvider provider,
        InfrastructureDeviceEventSink sink,
        bool ownsProvider,
        ILogger<InfrastructureDeviceEventSink> logger,
        TimerCountingTimeProvider clock) : IAsyncDisposable
    {
        public async Task RunRetriesAsync(int failedPasses, int alreadyRun = 0)
        {
            for (var pass = alreadyRun + 1; pass <= alreadyRun + failedPasses; pass++)
                await Clock.AdvanceOnceCreatedAsync(pass, DeviceIngestQueue.FailedPassRetryDelay);
        }

        public TimerCountingTimeProvider Clock { get; } = clock;

        public Task StopAsync()
        {
            var stopped = Sink.DisposeAsync().AsTask();
            Clock.Advance(InfrastructureDeviceEventSink.EndingBound);
            return stopped;
        }

        public int Logged(LogLevel level) => logger.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0]! == level);

        public ServiceProvider Provider { get; } = provider;
        public InfrastructureDeviceEventSink Sink { get; } = sink;

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            if (ownsProvider) Provider.Dispose();
        }
    }

    private sealed class ProcessGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }

        public void Release() => _release.TrySetResult();
    }
}

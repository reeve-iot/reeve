using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class StateUpdateBatcherTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    private readonly Channel<int> channel = Channel.CreateUnbounded<int>();
    private readonly TimerCountingTimeProvider time = new();

    private StateUpdateBatcher<int> Batcher(int maxBatchSize = 50, TimeSpan? window = null) =>
        new(channel.Reader, maxBatchSize, window ?? Window, time);

    [Fact]
    public async Task A_lone_update_is_held_for_the_window_and_released_when_it_elapses()
    {
        var batch = new List<int>();
        var read = Batcher().ReadAsync(batch, CancellationToken.None);
        channel.Writer.TryWrite(1);

        await time.WaitForTimersAsync(1);
        read.IsCompleted.Should().BeFalse("the batch stays open for the window after its first update");

        time.Advance(Window - TimeSpan.FromMilliseconds(1));
        read.IsCompleted.Should().BeFalse("the window has not elapsed yet");

        time.Advance(TimeSpan.FromMilliseconds(1));
        await read.WaitAsync(Settle);
        batch.Should().Equal(1);
    }

    [Fact]
    public async Task Updates_arriving_inside_the_window_join_the_batch()
    {
        var batch = new List<int>();
        channel.Writer.TryWrite(1);
        var read = Batcher().ReadAsync(batch, CancellationToken.None);

        time.Advance(TimeSpan.FromMilliseconds(3));
        channel.Writer.TryWrite(2);
        channel.Writer.TryWrite(3);
        time.Advance(Window);
        await read.WaitAsync(Settle);

        batch.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task An_update_after_the_window_opens_the_next_batch()
    {
        var batcher = Batcher();
        var first = new List<int>();
        channel.Writer.TryWrite(1);
        var read = batcher.ReadAsync(first, CancellationToken.None);
        time.Advance(Window);
        await read.WaitAsync(Settle);

        channel.Writer.TryWrite(2);
        var second = new List<int>();
        read = batcher.ReadAsync(second, CancellationToken.None);
        time.Advance(Window);
        await read.WaitAsync(Settle);

        first.Should().Equal(1);
        second.Should().Equal(2);
    }

    [Fact]
    public async Task A_backlog_that_fills_a_batch_is_released_without_waiting()
    {
        for (var i = 0; i < 7; i++) channel.Writer.TryWrite(i);
        var batch = new List<int>();

        await Batcher(maxBatchSize: 5).ReadAsync(batch, CancellationToken.None).WaitAsync(Settle);

        batch.Should().Equal(0, 1, 2, 3, 4);
        channel.Reader.Count.Should().Be(2, "what does not fit waits for the next batch");
    }

    [Fact]
    public async Task A_batch_filled_during_the_window_still_stops_at_the_limit()
    {
        var batch = new List<int>();
        channel.Writer.TryWrite(0);
        var read = Batcher(maxBatchSize: 3).ReadAsync(batch, CancellationToken.None);
        for (var i = 1; i < 6; i++) channel.Writer.TryWrite(i);
        time.Advance(Window);
        await read.WaitAsync(Settle);

        batch.Should().Equal(0, 1, 2);
        channel.Reader.Count.Should().Be(3);
    }

    [Fact]
    public async Task A_zero_window_takes_only_what_is_already_queued()
    {
        channel.Writer.TryWrite(1);
        channel.Writer.TryWrite(2);
        var batch = new List<int>();

        await Batcher(window: TimeSpan.Zero).ReadAsync(batch, CancellationToken.None).WaitAsync(Settle);

        batch.Should().Equal(1, 2);
    }

    [Fact]
    public async Task Cancelling_inside_the_window_keeps_what_was_read_so_the_caller_can_account_for_it()
    {
        using var cts = new CancellationTokenSource();
        var batch = new List<int>();
        channel.Writer.TryWrite(1);
        var read = Batcher().ReadAsync(batch, cts.Token);

        await cts.CancelAsync();

        await read.Invoking(r => r.WaitAsync(Settle)).Should().ThrowAsync<OperationCanceledException>();
        batch.Should().Equal(1);
    }
}

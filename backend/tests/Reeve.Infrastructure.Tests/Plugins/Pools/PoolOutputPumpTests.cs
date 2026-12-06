using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolOutputPumpTests
{
    [Fact]
    public async Task Lines_reach_the_consumer_in_order()
    {
        await using var streams = new DuplexStreams();
        var delivered = new ConcurrentQueue<string>();
        var pump = new PoolOutputPump(new StreamReader(streams.BInput), delivered.Enqueue);

        await WriteAsync(streams, "first\nsecond\r\nthird\n");
        await streams.AOutput.DisposeAsync();
        await pump.Completed.WaitAsync(TimeSpan.FromSeconds(60));

        delivered.Should().Equal("first", "second", "third");
    }

    [Fact]
    public async Task The_last_twenty_lines_are_kept()
    {
        await using var streams = new DuplexStreams();
        var pump = new PoolOutputPump(new StreamReader(streams.BInput), _ => { });

        await WriteAsync(streams, string.Concat(Enumerable.Range(1, 30).Select(number => $"line {number}\n")));
        await streams.AOutput.DisposeAsync();
        await pump.Completed.WaitAsync(TimeSpan.FromSeconds(60));

        pump.LastLines.Should().Equal(Enumerable.Range(11, 20).Select(number => $"line {number}"));
    }

    [Fact]
    public async Task A_line_longer_than_the_cap_is_cut()
    {
        await using var streams = new DuplexStreams();
        var delivered = new ConcurrentQueue<string>();
        var pump = new PoolOutputPump(new StreamReader(streams.BInput), delivered.Enqueue);

        await WriteAsync(streams, new string('x', 100_000) + "\nnext\n");
        await streams.AOutput.DisposeAsync();
        await pump.Completed.WaitAsync(TimeSpan.FromSeconds(60));

        delivered.Should().HaveCount(2);
        delivered.First().Should().HaveLength(PoolOutputPump.MaxLineChars);
        delivered.Last().Should().Be("next");
    }

    [Fact]
    public async Task A_slow_consumer_does_not_stop_the_pump()
    {
        await using var streams = new DuplexStreams();
        using var gate = new SemaphoreSlim(0);
        var delivered = 0;
        var firstDelivered = new TaskCompletionSource();
        var pump = new PoolOutputPump(new StreamReader(streams.BInput), _ =>
        {
            if (Interlocked.Increment(ref delivered) == 1)
            {
                firstDelivered.SetResult();
                gate.Wait();
            }
        });

        await WriteAsync(streams, "0\n");
        await firstDelivered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await WriteAsync(streams, string.Concat(Enumerable.Range(1, 4_999).Select(number => $"{number}\n")));
        await streams.AOutput.DisposeAsync();
        await pump.ReadCompleted.WaitAsync(TimeSpan.FromSeconds(60));

        pump.DroppedLines.Should().BeGreaterThan(0);
        gate.Release();
        await pump.Completed.WaitAsync(TimeSpan.FromSeconds(60));
        (Volatile.Read(ref delivered) + pump.DroppedLines).Should().Be(5_000);
    }

    [Fact]
    public async Task A_consumer_that_throws_does_not_stop_later_lines()
    {
        await using var streams = new DuplexStreams();
        var delivered = new ConcurrentQueue<string>();
        var pump = new PoolOutputPump(new StreamReader(streams.BInput), line =>
        {
            if (line == "bad")
            {
                throw new InvalidOperationException("The consumer failed.");
            }

            delivered.Enqueue(line);
        });

        await WriteAsync(streams, "good\nbad\nlater\n");
        await streams.AOutput.DisposeAsync();
        await pump.Completed.WaitAsync(TimeSpan.FromSeconds(60));

        delivered.Should().Equal("good", "later");
        pump.DroppedLines.Should().Be(1);
    }

    private static async Task WriteAsync(DuplexStreams streams, string text)
    {
        await streams.AOutput.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
        await streams.AOutput.FlushAsync();
    }
}

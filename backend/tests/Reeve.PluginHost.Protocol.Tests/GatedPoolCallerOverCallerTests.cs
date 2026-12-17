using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class GatedPoolCallerOverCallerTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_gate_over_any_caller_holds_the_calls_beyond_its_limit_until_one_ends()
    {
        var inner = new HoldingCaller();
        using var gate = new GatedPoolCaller(inner, new FakeTimeProvider(), 2);

        var calls = Enumerable.Range(0, 3).Select(index => Call(gate, new PoolCallOptions(Owner: "owner-" + index))).ToList();
        await inner.Entered(2).WaitAsync(Guard);

        inner.Options.Should().HaveCount(2);
        inner.ReleaseOne();
        await inner.Entered(3).WaitAsync(Guard);
        inner.ReleaseOne();
        inner.ReleaseOne();
        await Task.WhenAll(calls).WaitAsync(Guard);
    }

    [Fact]
    public async Task The_options_of_a_call_reach_the_caller_it_wraps_with_the_deadline_that_is_left()
    {
        var clock = new FakeTimeProvider();
        var inner = new HoldingCaller();
        using var gate = new GatedPoolCaller(inner, clock, 1);
        var binding = Guid.NewGuid();
        var first = Call(gate, new PoolCallOptions(Owner: "a"));
        var second = Call(gate, new PoolCallOptions(Deadline: TimeSpan.FromSeconds(30), Lane: "lane", Owner: "a", Class: PoolCallClass.Normal, Route: new PoolRoute.Binding(binding)));
        await inner.Entered(1).WaitAsync(Guard);

        clock.Advance(TimeSpan.FromSeconds(10));
        inner.ReleaseOne();
        await inner.Entered(2).WaitAsync(Guard);
        inner.ReleaseOne();
        await Task.WhenAll(first, second).WaitAsync(Guard);

        var sent = inner.Options[1];
        sent.Lane.Should().Be("lane");
        sent.Binding.Should().Be(binding);
        sent.Deadline.Should().Be(TimeSpan.FromSeconds(20));
    }

    private static Task<PoolEmpty> Call(GatedPoolCaller gate, PoolCallOptions options) =>
        gate.CallAsync("t", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, CancellationToken.None);

    private sealed class HoldingCaller : IPoolCaller
    {
        private readonly List<PoolCallOptions> options = [];
        private readonly Queue<TaskCompletionSource> held = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public IReadOnlyList<PoolCallOptions> Options
        {
            get
            {
                lock (options)
                {
                    return [.. options];
                }
            }
        }

        public Task Entered(int count)
        {
            lock (options)
            {
                if (options.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task;
            }
        }

        public void ReleaseOne()
        {
            TaskCompletionSource? next;
            lock (options)
            {
                held.TryDequeue(out next);
            }

            next?.SetResult();
        }

        public async Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions callOptions, CancellationToken cancellationToken)
        {
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (options)
            {
                options.Add(callOptions);
                held.Enqueue(mine);
                foreach (var (count, signal) in waiting.Where(entry => options.Count >= entry.Count).ToList())
                {
                    signal.TrySetResult();
                }
            }

            await mine.Task.ConfigureAwait(false);
            return (TResponse)(object)new PoolEmpty();
        }
    }
}

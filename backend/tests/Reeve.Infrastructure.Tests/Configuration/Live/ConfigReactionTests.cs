using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

public sealed class ConfigReactionTests : IAsyncLifetime
{
    private readonly ObservedTime time = new();
    private readonly SettableView view = new();
    private readonly Channel<Run> runs = Channel.CreateUnbounded<Run>();
    private readonly AsyncLocal<string?> caller = new();
    private readonly ConfigReaction<string> reaction;
    private int active;

    public ConfigReactionTests() =>
        reaction = new ConfigReaction<string>(view, ReactAsync, time, NullLogger<ConfigReaction<string>>.Instance);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await reaction.StopAsync(new CancellationToken(canceled: true));
        reaction.Dispose();
    }

    [Fact]
    public async Task It_runs_at_start_and_after_a_change()
    {
        view.Set("a");
        await reaction.StartAsync(CancellationToken.None);
        var first = await runs.NextAsync();
        first.State.Should().Be("a");
        first.Work.SetResult();

        view.Set("b");

        (await runs.NextAsync()).State.Should().Be("b");
    }

    [Fact]
    public async Task A_newer_state_cancels_the_running_work_and_follows_it_alone()
    {
        view.Set("a");
        await reaction.StartAsync(CancellationToken.None);
        var first = await runs.NextAsync();

        view.Set("b");
        view.Set("c");
        await first.Cancelled.Guarded();
        first.Work.SetResult();
        var next = await runs.NextAsync();
        if (next.State == "b")
        {
            next.Work.SetResult();
            next = await runs.NextAsync();
        }

        next.State.Should().Be("c");
        next.Alone.Should().BeTrue();
    }

    [Fact]
    public async Task A_failure_is_repeated_with_growing_pauses_until_it_succeeds()
    {
        view.Set("a");
        await reaction.StartAsync(CancellationToken.None);

        foreach (var pause in new[] { 1, 5, 15, 60, 60 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
        {
            (await runs.NextAsync()).Work.SetException(new InvalidOperationException("not now"));
            await time.TimerStartedAsync(pause);
            time.Advance(pause);
        }

        (await runs.NextAsync()).State.Should().Be("a");
    }

    [Fact]
    public async Task A_group_that_loads_late_starts_the_work_at_once()
    {
        await reaction.StartAsync(CancellationToken.None);
        await time.TimerStartedAsync(TimeSpan.FromSeconds(1));

        view.Set("a");

        (await runs.NextAsync()).State.Should().Be("a");
    }

    [Fact]
    public async Task The_work_carries_nothing_of_the_caller_that_changed_the_configuration()
    {
        view.Set("a");
        await reaction.StartAsync(CancellationToken.None);
        (await runs.NextAsync()).Work.SetResult();

        caller.Value = "the request that saved";
        view.Set("b");

        (await runs.NextAsync()).Caller.Should().BeNull();
    }

    private async Task ReactAsync(string state, CancellationToken cancellationToken)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        var run = new Run(
            state, Interlocked.Increment(ref active) == 1, caller.Value, cancelled.Task,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        runs.Writer.TryWrite(run);
        try
        {
            await run.Work.Task;
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    private sealed record Run(string State, bool Alone, string? Caller, Task Cancelled, TaskCompletionSource Work);

    private sealed class SettableView : IConfigView<string>
    {
        private volatile string? state;

        public event Action? Changed;

        public string Current => state ?? throw new ConfigurationNotLoadedException("Test");

        public string? TryGet() => state;

        public void Set(string next)
        {
            state = next;
            Changed?.Invoke();
        }
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Services;
using StackExchange.Redis;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowWatcherLeaseServiceTests
{
    [Fact]
    public async Task Redis_timeout_does_not_stop_the_next_refresh()
    {
        var clock = new ManualTimeProvider();
        var registry = new RefreshRegistry();
        using var service = new WorkflowWatcherLeaseService(registry, NullLogger<WorkflowWatcherLeaseService>.Instance, clock);
        await service.StartAsync(CancellationToken.None);

        await clock.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance();
        await registry.FirstRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await registry.SecondRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));

        registry.Count.Should().Be(2);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_first_refresh_runs_at_start_before_any_timer_tick()
    {
        var clock = new ManualTimeProvider();
        var registry = new CountingRegistry();
        using var service = new WorkflowWatcherLeaseService(registry, NullLogger<WorkflowWatcherLeaseService>.Instance, clock);

        await service.StartAsync(CancellationToken.None);
        await clock.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        registry.Count.Should().Be(1, "a restarted replica must not stay blind for the first 30 s");
        await service.StopAsync(CancellationToken.None);
    }

    private sealed class CountingRegistry : IWorkflowWatcherRegistry
    {
        private int _count;
        public int Count => _count;
        public Task AddAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveConnectionAsync(string connectionId) => Task.CompletedTask;
        public bool HasWatchers(Guid workflowId) => false;
        public Task RefreshAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }
    }

    private sealed class RefreshRegistry : IWorkflowWatcherRegistry
    {
        private int _count;
        public int Count => _count;
        public TaskCompletionSource FirstRefresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondRefresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task AddAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveConnectionAsync(string connectionId) => Task.CompletedTask;
        public bool HasWatchers(Guid workflowId) => false;
        public Task RefreshAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _count) == 1)
            {
                FirstRefresh.TrySetResult();
                throw new RedisTimeoutException(CommandFlags.None, "temporary timeout", CommandStatus.Unknown);
            }
            SecondRefresh.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private ManualTimer? _timer;
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new ManualTimer(callback, state);
            TimerCreated.TrySetResult();
            return _timer;
        }
        public void Advance() => _timer!.Fire();
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Fire() => callback(state);
    }
}

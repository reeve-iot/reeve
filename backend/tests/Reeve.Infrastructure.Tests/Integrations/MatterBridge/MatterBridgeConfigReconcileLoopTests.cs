using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeConfigReconcileLoopTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task The_start_a_wake_and_a_tick_each_run_a_pass_and_stopping_ends_the_loop_without_a_warning()
    {
        var time = new FakeTimeProvider();
        var passes = Channel.CreateUnbounded<bool>();
        var log = new WarningLog();
        using var loop = new MatterBridgeConfigReconcileLoop(
            (ticked, _) =>
            {
                passes.Writer.TryWrite(ticked);
                return Task.CompletedTask;
            },
            time,
            Interval,
            log);

        loop.Start();
        (await passes.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)).Should().BeTrue();
        loop.Wake();
        (await passes.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)).Should().BeFalse();

        time.Advance(Interval);
        (await passes.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)).Should().BeTrue();

        await loop.StopAsync().WaitAsync(HangGuard);
        log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_while_a_pass_is_running_ends_the_loop_without_a_warning()
    {
        var time = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new WarningLog();
        using var loop = new MatterBridgeConfigReconcileLoop(
            async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            },
            time,
            Interval,
            log);

        loop.Start();
        loop.Wake();
        await entered.Task.WaitAsync(HangGuard);

        await loop.StopAsync().WaitAsync(HangGuard);
        log.Warnings.Should().BeEmpty();
    }

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}

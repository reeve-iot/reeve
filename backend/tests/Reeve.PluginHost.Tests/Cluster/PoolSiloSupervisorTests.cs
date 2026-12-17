using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSiloSupervisorTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);

    private readonly FilesTestDirectory directory = new();
    private readonly ObservedTimeProvider time = new();
    private readonly RecordingLoggerFactory logs = new();
    private readonly CancellationTokenSource stop = new();

    public void Dispose()
    {
        stop.Dispose();
        directory.Dispose();
    }

    [Fact]
    public async Task A_silo_that_cannot_start_is_retried_after_the_backoff_and_the_run_goes_on_with_a_warning()
    {
        var launches = new Launches(new PoolBackendException("The backend answered HTTP 503."), new FakeRun());
        var run = Supervisor(launches, Readiness()).RunAsync(stop.Token);

        await logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("503", StringComparison.Ordinal));
        await time.WhenTimersCreated(1);
        run.IsCompleted.Should().BeFalse("a backend that is down must not end the process");
        time.Advance(FirstDelay);
        await launches.Started(2);

        launches.Count.Should().Be(2);
        await StopAsync(run);
    }

    [Fact]
    public async Task A_silo_that_is_active_marks_the_pool_ready_with_its_session_and_a_stop_ends_it_and_the_mark()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker);
        using var session = readiness.SessionConnected();
        var silo = new FakeRun();
        var run = Supervisor(new Launches(silo), readiness).RunAsync(stop.Token);

        await silo.EndedRead.WaitAsync(HangGuard);

        File.Exists(marker.Path).Should().BeTrue();
        await StopAsync(run);
        silo.Disposed.Should().BeTrue();
        File.Exists(marker.Path).Should().BeFalse();
    }

    [Fact]
    public async Task A_silo_that_stops_on_its_own_is_started_again_and_the_pool_is_not_ready_meanwhile()
    {
        var marker = new PoolReadyMarker(directory.Combine("ready"));
        var readiness = new PoolReadiness(marker);
        using var session = readiness.SessionConnected();
        var first = new FakeRun();
        var launches = new Launches(first, new FakeRun());
        var run = Supervisor(launches, readiness).RunAsync(stop.Token);
        await first.EndedRead.WaitAsync(HangGuard);

        first.End();
        await time.WhenTimersCreated(1);

        File.Exists(marker.Path).Should().BeFalse();
        first.Disposed.Should().BeTrue();
        time.Advance(FirstDelay);
        await launches.Started(2);
        await StopAsync(run);
    }

    [Fact]
    public async Task A_silo_the_cluster_declares_dead_reaches_the_supervisor_through_the_fatal_handler_and_is_replaced_by_a_new_one()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PoolSiloFatalErrorHandler(ended, logs.CreateLogger("fatal"));
        var first = new FakeRun(ended);
        var launches = new Launches(first, new FakeRun());
        var run = Supervisor(launches, Readiness()).RunAsync(stop.Token);
        await first.EndedRead.WaitAsync(HangGuard);

        handler.OnFatalException(this, "KillMyselfLocally", new InvalidOperationException("declared dead"));
        await time.WhenTimersCreated(1);
        time.Advance(FirstDelay);
        await launches.Started(2);

        first.Disposed.Should().BeTrue();
        var warnings = logs.Entries.Where(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("KillMyselfLocally", StringComparison.Ordinal)).ToList();
        warnings.Should().ContainSingle().Which.Message.Should().Contain("declared dead");
        await StopAsync(run);
    }

    [Fact]
    public async Task A_revoked_token_ends_the_supervisor_without_a_retry()
    {
        var launches = new Launches(new PoolTokenRevokedException());

        await Supervisor(launches, Readiness()).RunAsync(stop.Token).WaitAsync(HangGuard);

        launches.Count.Should().Be(1);
        time.TimersCreated.Should().Be(0);
    }

    private PoolSiloSupervisor Supervisor(Launches launches, PoolReadiness readiness) =>
        new(launches.LaunchAsync, readiness, () => new ReconnectBackoff(nextUnitSample: () => 0.5), time, logs.CreateLogger("supervisor"));

    private static PoolReadiness Readiness() => new(null);

    private async Task StopAsync(Task run)
    {
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    private sealed class Launches(params object[] results)
    {
        private readonly Queue<object> queue = new(results);
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private readonly object gate = new();

        public int Count { get; private set; }

        public Task<IPoolSiloRun> LaunchAsync(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Count++;
                foreach (var wait in waiting.Where(wait => wait.Count <= Count).ToList())
                {
                    waiting.Remove(wait);
                    wait.Signal.TrySetResult();
                }

                return queue.Dequeue() switch
                {
                    Exception exception => Task.FromException<IPoolSiloRun>(exception),
                    FakeRun run => Task.FromResult<IPoolSiloRun>(run),
                    _ => throw new InvalidOperationException("The scripted launch is not a known case."),
                };
            }
        }

        public Task Started(int count)
        {
            lock (gate)
            {
                if (Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task.WaitAsync(HangGuard);
            }
        }
    }

    private sealed class FakeRun : IPoolSiloRun
    {
        private readonly TaskCompletionSource ended;
        private readonly TaskCompletionSource endedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeRun(TaskCompletionSource? ended = null) =>
            this.ended = ended ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Ended
        {
            get
            {
                endedRead.TrySetResult();
                return ended.Task;
            }
        }

        public Task EndedRead => endedRead.Task;

        public bool Disposed { get; private set; }

        public void End() => ended.TrySetResult();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

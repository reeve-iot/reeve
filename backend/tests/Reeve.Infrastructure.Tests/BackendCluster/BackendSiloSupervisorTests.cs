using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orleans;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloSupervisorTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);

    private readonly ObservedTimeProvider time = new();
    private readonly RecordingLoggerProvider logs = new();
    private readonly StartableLifetime lifetime = new();
    private readonly List<BackendSiloSupervisor> started = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var supervisor in started)
        {
            await supervisor.StopAsync(CancellationToken.None);
            supervisor.Dispose();
        }
    }

    [Fact]
    public async Task In_safe_mode_no_silo_is_ever_started_even_after_the_application_started()
    {
        var launches = new Launches(new FakeRun());
        var gate = Gate(safeMode: true);
        var supervisor = await StartAsync(launches, gate, safeMode: true);

        lifetime.Start();
        await supervisor.ExecuteTask!.WaitAsync(HangGuard);

        launches.Count.Should().Be(0);
        gate.Status.State.Should().Be(BackendSiloState.SafeMode);
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>();
    }

    [Fact]
    public async Task No_silo_starts_before_the_application_started_and_one_starts_off_the_start_path_after_it()
    {
        var run = new FakeRun();
        var launches = new Launches(run);
        var gate = Gate();

        var supervisor = await StartAsync(launches, gate);
        await lifetime.StartedRead.WaitAsync(HangGuard);

        launches.Count.Should().Be(0);
        gate.Status.State.Should().Be(BackendSiloState.Starting);
        supervisor.ExecuteTask!.IsCompleted.Should().BeFalse();

        lifetime.Start();
        await launches.Started(1);
        await run.EndedRead.WaitAsync(HangGuard);

        gate.Status.State.Should().Be(BackendSiloState.Up);
        gate.Grains.Should().BeSameAs(run.Grains);
    }

    [Fact]
    public async Task A_silo_that_ends_on_its_own_is_disposed_and_replaced_after_the_backoff_on_fake_time()
    {
        var first = new FakeRun();
        var second = new FakeRun();
        var launches = new Launches(first, second);
        var gate = Gate();
        await StartAsync(launches, gate);
        lifetime.Start();
        await first.EndedRead.WaitAsync(HangGuard);

        first.End();
        await time.WaitForTimerAsync(FirstDelay);

        first.Disposed.Should().BeTrue();
        gate.Status.State.Should().Be(BackendSiloState.Restarting);
        var whileRestarting = () => gate.Grains;
        whileRestarting.Should().Throw<WorkflowHostStartingException>();
        launches.Count.Should().Be(1);

        time.Advance(FirstDelay);
        await second.EndedRead.WaitAsync(HangGuard);

        launches.Count.Should().Be(2);
        gate.Grains.Should().BeSameAs(second.Grains);
        logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("ended on its own"));
    }

    [Fact]
    public async Task A_silo_that_fails_to_start_is_retried_after_the_backoff_and_the_gate_names_the_failure()
    {
        var run = new FakeRun();
        var launches = new Launches(new InvalidOperationException("no address to advertise"), run);
        var gate = Gate();
        await StartAsync(launches, gate);
        lifetime.Start();
        await time.WaitForTimerAsync(FirstDelay);

        gate.Status.State.Should().Be(BackendSiloState.Restarting);
        gate.Status.Detail.Should().Contain("no address to advertise");
        logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no address to advertise"));

        time.Advance(FirstDelay);
        await run.EndedRead.WaitAsync(HangGuard);

        gate.Status.State.Should().Be(BackendSiloState.Up);
    }

    [Fact]
    public async Task A_host_stop_during_the_start_of_the_silo_ends_the_supervisor_without_a_warning_whatever_the_silo_throws()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<IBackendSiloRun>> hangUntilStopped = async stop =>
        {
            entered.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("the lifecycle was cancelled");
            }

            throw new InvalidOperationException("unreachable");
        };
        var gate = Gate();
        var supervisor = await StartAsync(new Launches(hangUntilStopped), gate);
        lifetime.Start();
        await entered.Task.WaitAsync(HangGuard);

        await supervisor.StopAsync(CancellationToken.None);

        supervisor.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        logs.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Stopping_the_supervisor_disposes_the_silo_and_closes_the_gate()
    {
        var run = new FakeRun();
        var gate = Gate();
        var supervisor = await StartAsync(new Launches(run), gate);
        lifetime.Start();
        await run.EndedRead.WaitAsync(HangGuard);

        await supervisor.StopAsync(CancellationToken.None);

        run.Disposed.Should().BeTrue();
        gate.Status.State.Should().NotBe(BackendSiloState.Up);
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>();
    }

    private static BackendClusterGate Gate(bool safeMode = false) => new(new SafeModeState(safeMode, safeMode ? "safe" : null));

    private async Task<BackendSiloSupervisor> StartAsync(Launches launches, BackendClusterGate gate, bool safeMode = false)
    {
        var supervisor = new BackendSiloSupervisor(
            launches.LaunchAsync,
            gate,
            new SafeModeState(safeMode, null),
            lifetime,
            () => new ReconnectBackoff(nextUnitSample: () => 0.5),
            time,
            logs.CreateLogger("supervisor"));
        started.Add(supervisor);
        await supervisor.StartAsync(CancellationToken.None);
        return supervisor;
    }

    private sealed class StartableLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource startedSource = new();
        private readonly TaskCompletionSource startedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted
        {
            get
            {
                startedRead.TrySetResult();
                return startedSource.Token;
            }
        }

        public Task StartedRead => startedRead.Task;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void Start() => startedSource.Cancel();

        public void StopApplication()
        {
        }
    }

    private sealed class Launches(params object[] results)
    {
        private readonly Queue<object> queue = new(results);
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private readonly object gate = new();

        public int Count { get; private set; }

        public Task<IBackendSiloRun> LaunchAsync(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Count++;
                foreach (var waiter in waiting.Where(waiter => Count >= waiter.Count).ToList())
                {
                    waiting.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }

                return queue.Dequeue() switch
                {
                    Exception exception => Task.FromException<IBackendSiloRun>(exception),
                    FakeRun run => Task.FromResult<IBackendSiloRun>(run),
                    Func<CancellationToken, Task<IBackendSiloRun>> script => script(cancellationToken),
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

    private sealed class FakeRun : IBackendSiloRun
    {
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource endedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IGrainFactory Grains { get; } = Substitute.For<IGrainFactory>();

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

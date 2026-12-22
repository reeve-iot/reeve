using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSyncHostedServicesStopTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly CapturingLogger<PluginRepositorySyncJob> syncLog = new();

    [Fact]
    public async Task The_sync_loop_ends_quietly_when_the_stop_interrupts_a_pass()
    {
        var job = SyncJob(out var interrupted);

        var run = await StopDuringPassAsync(job, interrupted, () => new OperationCanceledException());

        run.Status.Should().Be(TaskStatus.RanToCompletion);
        syncLog.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task The_sync_loop_logs_a_fault_met_during_the_stop_and_still_ends_without_faulting_the_host()
    {
        var job = SyncJob(out var interrupted);

        var run = await StopDuringPassAsync(job, interrupted, () => new InvalidOperationException("the database went away"));

        run.Status.Should().Be(TaskStatus.RanToCompletion);
        syncLog.Errors.Should().ContainSingle();
    }

    [Fact]
    public async Task The_sync_loop_ends_without_a_walk_once_the_tenure_is_lost()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var context = new Reeve.Tests.Shared.TestOwnedContext(PluginRepositorySyncJob.Key);
        context.Revoke();
        var job = new PluginRepositorySyncJob(scopes, Options.Create(new PluginsOptions()), TimeProvider.System, syncLog)
        {
            StartDelay = TimeSpan.Zero,
        };

        await job.RunAsync(context, CancellationToken.None).WaitAsync(Bound);

        scopes.ReceivedCalls().Should().BeEmpty("a replica that no longer owns the kind lists and walks nothing");
        syncLog.Errors.Should().BeEmpty();
    }

    private PluginRepositorySyncJob SyncJob(out FaultGate gate)
    {
        var faultGate = gate = new FaultGate();
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => faultGate.EnterAndWait());
        return new PluginRepositorySyncJob(scopes, Options.Create(new PluginsOptions()), TimeProvider.System, syncLog)
        {
            StartDelay = TimeSpan.Zero,
        };
    }

    private static async Task<Task> StopDuringPassAsync(PluginRepositorySyncJob job, FaultGate interrupted, Func<Exception> fault)
    {
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => job.RunAsync(new Reeve.Tests.Shared.TestOwnedContext(PluginRepositorySyncJob.Key), stop.Token));
        await interrupted.Entered.Task.WaitAsync(Bound);
        await stop.CancelAsync();
        interrupted.Fail(fault);
        await run.WaitAsync(Bound);
        return run;
    }

    private sealed class FaultGate
    {
        private readonly TaskCompletionSource<Func<Exception>> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Fail(Func<Exception> fault) => release.SetResult(fault);

        public IServiceScope EnterAndWait()
        {
            Entered.TrySetResult();
            throw release.Task.GetAwaiter().GetResult()();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}

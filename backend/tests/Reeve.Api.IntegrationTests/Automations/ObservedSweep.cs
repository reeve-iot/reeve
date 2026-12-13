using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.Automations;

internal sealed class ObservedSweep<TService>(IServiceProvider services) : IWorkflowLeaderGate, ILogger<TService>
{
    private readonly ILogger<TService> host = services.GetRequiredService<ILogger<TService>>();
    private readonly SingleReplicaLeaderGate gate = new();
    private readonly ConcurrentQueue<string> faults = new();
    private int completedRuns;

    public async Task RunUnderLeaderAsync(string key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        await gate.RunUnderLeaderAsync(key, work, cancellationToken);
        Interlocked.Increment(ref completedRuns);
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => host.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        host.Log(logLevel, eventId, state, exception, formatter);
        if (logLevel >= LogLevel.Warning)
        {
            faults.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }

    public void ShouldHaveSweptCleanly()
    {
        Volatile.Read(ref completedRuns).Should()
            .Be(1, "the tick has to reach the sweep's work, or the assertions after it test nothing");
        faults.Should()
            .BeEmpty("the sweep logs and swallows its faults, so a logged fault means the rule never decided");
    }
}

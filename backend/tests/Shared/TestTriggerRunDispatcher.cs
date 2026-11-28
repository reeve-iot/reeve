using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Tests.Shared;

internal static class TestTriggerRunDispatcher
{
    public static TriggerRunDispatcher Unstarted() => Build(new TriggerRunOptions());

    public static async Task<TriggerRunDispatcher> StartedAsync(int maxConcurrent = 4, int queueCapacity = 1_000)
    {
        var dispatcher = Build(new TriggerRunOptions { MaxConcurrent = maxConcurrent, QueueCapacity = queueCapacity });
        await dispatcher.StartAsync(CancellationToken.None);
        return dispatcher;
    }

    public static Task RunsFinishedAsync(this TriggerRunDispatcher dispatcher) =>
        dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    public static async Task StopAndDisposeAsync(this TriggerRunDispatcher dispatcher)
    {
        await dispatcher.StopAsync(CancellationToken.None);
        dispatcher.Dispose();
    }

    private static TriggerRunDispatcher Build(TriggerRunOptions options) =>
        new(
            Options.Create(options),
            new DomainMetrics(new UnsharedMeterFactory()),
            NullLogger<TriggerRunDispatcher>.Instance);

    private sealed class UnsharedMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);

        public void Dispose()
        {
        }
    }
}

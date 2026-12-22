using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunMetricsTests
{
    private const string Gauge = "reeve_active_workflows";
    private const string Total = "reeve_workflow_executions_total";
    private const string Duration = "reeve_workflow_execution_duration_seconds";

    [Fact]
    public void The_gauge_and_the_end_of_a_run_are_recorded_apart()
    {
        using var services = new ServiceCollection().AddMetrics().AddSingleton<DomainMetrics>().BuildServiceProvider();
        var factory = services.GetRequiredService<IMeterFactory>();
        var measured = new List<(string Name, double Value, string? Status)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, listening) =>
        {
            if (instrument.Meter.Scope == factory && instrument.Name is Gauge or Total or Duration)
            {
                listening.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => measured.Add((instrument.Name, value, StatusOf(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => measured.Add((instrument.Name, value, StatusOf(tags))));
        var metrics = new WorkflowRunMetrics(services.GetRequiredService<DomainMetrics>());
        listener.Start();

        metrics.RunStartedExecuting();
        metrics.RunStoppedExecuting();
        metrics.RunFinished("failed", 12);

        measured.Should().Equal((Gauge, 1, null), (Gauge, -1, null), (Total, 1, "failed"), (Duration, 12, "failed"));
    }

    private static string? StatusOf(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == "status")
            {
                return (string?)tag.Value;
            }
        }

        return null;
    }
}

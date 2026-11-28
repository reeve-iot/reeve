using System.Diagnostics.Metrics;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperMetrics : IDisposable
{
    public const string MeterName = "Reeve.Helpers";

    public const string EvaluationsTriggeredTotal = "reeve_helper_evaluations_triggered_total";
    public const string EvaluationDroppedTotal = "reeve_helper_evaluation_dropped_total";
    public const string DependenciesRegisteredGauge = "reeve_helper_dependencies_registered";
    public const string EvaluationQueueDepth = "reeve_helper_evaluation_queue_depth";

    private readonly Meter _meter;
    private readonly Counter<long> _evaluationsTriggered;

    private readonly ObservableGauge<int> _queueDepth;
    private Func<int>? _queueDepthProvider;
    private Func<long>? _dependencyCountProvider;

    public HelperMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);

        _evaluationsTriggered = _meter.CreateCounter<long>(
            EvaluationsTriggeredTotal,
            description: "Total number of helper evaluation requests triggered. Label: trigger_source (device|helper|user).");

        _meter.CreateCounter<long>(
            EvaluationDroppedTotal,
            description: "Total number of helper evaluation requests dropped due to queue overflow.");

        _queueDepth = _meter.CreateObservableGauge<int>(
            EvaluationQueueDepth,
            () => _queueDepthProvider?.Invoke() ?? 0,
            description: "Current number of pending helper evaluation requests in the queue.");

        _meter.CreateObservableGauge<long>(
            DependenciesRegisteredGauge,
            () => _dependencyCountProvider?.Invoke() ?? 0,
            description: "Total number of helper expression dependency rows.");
    }

    public void SetQueueDepthProvider(Func<int> provider)
    {
        _queueDepthProvider = provider;
    }

    public void SetDependencyCountProvider(Func<long> provider) =>
        _dependencyCountProvider = provider ?? throw new ArgumentNullException(nameof(provider));

    public void RecordEvaluationTriggered(string triggerSource)
    {
        _evaluationsTriggered.Add(1, new KeyValuePair<string, object?>("trigger_source", triggerSource));
    }

    public void Dispose() => _meter.Dispose();
}

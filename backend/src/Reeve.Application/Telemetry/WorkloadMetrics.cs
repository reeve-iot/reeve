using System.Diagnostics.Metrics;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Telemetry;

public sealed class WorkloadMetrics : IDisposable
{
    public const string MeterName = "Reeve.Workloads";

    public const string InstancesByStateGauge = "reeve_workload_instances";

    private static readonly WorkloadInstanceState[] AllStates =
        (WorkloadInstanceState[])Enum.GetValues(typeof(WorkloadInstanceState));

    private readonly Meter meter;
    private readonly ObservableGauge<int> instancesByState;
    private Func<IReadOnlyDictionary<WorkloadInstanceState, int>>? countProvider;

    public WorkloadMetrics(IMeterFactory meterFactory)
    {
        meter = meterFactory.Create(MeterName);

        instancesByState = meter.CreateObservableGauge(
            InstancesByStateGauge,
            ObserveInstancesByState,
            description: "Live count of managed workload instances by lifecycle state. Label: state (the WorkloadInstanceState enum name).");
    }

    public void SetCountProvider(Func<IReadOnlyDictionary<WorkloadInstanceState, int>> provider)
    {
        countProvider = provider;
    }

    private IEnumerable<Measurement<int>> ObserveInstancesByState()
    {
        var counts = countProvider?.Invoke();
        foreach (var state in AllStates)
        {
            var count = counts is not null && counts.TryGetValue(state, out var value) ? value : 0;
            yield return new Measurement<int>(
                count,
                new KeyValuePair<string, object?>("state", state.ToString()));
        }
    }

    public void Dispose() => meter.Dispose();
}

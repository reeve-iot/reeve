using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.Automations;

internal sealed class WakeOutcomeProbe : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly List<string> outcomes = [];

    public WakeOutcomeProbe(IServiceProvider services)
    {
        var scope = services.GetRequiredService<IMeterFactory>();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, scope) && instrument.Name == "reeve_workflow_suspension_wakes_total")
                self.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                    lock (outcomes) outcomes.Add(tag.Value?.ToString() ?? "");
            }
        });
        listener.Start();
    }

    public IReadOnlyList<string> Outcomes
    {
        get { lock (outcomes) return [.. outcomes]; }
    }

    public string Describe()
    {
        lock (outcomes)
            return outcomes.Count == 0 ? "wakes: none recorded" : "wakes: " + string.Join(", ", outcomes);
    }

    public void Dispose() => listener.Dispose();
}

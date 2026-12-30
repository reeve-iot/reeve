using Reeve.Domain.Entities;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

internal sealed class GeofenceFireRig(Guid userId) : IAutomationFires, IConfigView<AutomationState>
{
    private readonly object gate = new();
    private readonly List<AutomationRow> automations = [];
    private readonly List<TriggerRow> triggers = [];
    private readonly Dictionary<Guid, ZoneCrossing> crossingsByTrigger = [];
    private readonly List<AutomationFire> fires = [];
    private AutomationState state = AutomationState.Build([], []);

    public IReadOnlyList<AutomationFire> Fires
    {
        get
        {
            lock (gate)
            {
                return [.. fires];
            }
        }
    }

    public IReadOnlyList<ZoneCrossing> Fired => [.. Fires.Select(fire => crossingsByTrigger[fire.TriggerId])];

    public void Watch(Guid geofenceId)
    {
        foreach (var entered in new[] { true, false })
        {
            var automation = new AutomationRow(Guid.NewGuid(), "Auto", true, Guid.NewGuid(), null, false, userId, AutomationTriggerMatchMode.Any);
            var trigger = new TriggerRow(
                Guid.NewGuid(),
                automation.Id,
                entered ? BuiltInTriggerTypes.GeofenceEnter : BuiltInTriggerTypes.GeofenceLeave,
                $$"""{"geofenceId":"{{geofenceId}}"}""",
                true);
            automations.Add(automation);
            triggers.Add(trigger);
            crossingsByTrigger.Add(trigger.Id, new ZoneCrossing(geofenceId, entered));
        }

        state = AutomationState.Build(automations, triggers);
    }

    public void Clear()
    {
        lock (gate)
        {
            fires.Clear();
        }
    }

    public AutomationState? TryGet() => state;

    public void Enqueue(AutomationFire fire)
    {
        lock (gate)
        {
            fires.Add(fire);
        }
    }

    public Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A location report never waits for a run.");
}

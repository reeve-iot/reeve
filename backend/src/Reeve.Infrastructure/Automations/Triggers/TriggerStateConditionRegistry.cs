namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class TriggerStateConditionRegistry
{
    private readonly Dictionary<string, ITriggerStateCondition> _conditions;

    public TriggerStateConditionRegistry(IEnumerable<ITriggerStateCondition> conditions)
    {
        _conditions = new Dictionary<string, ITriggerStateCondition>(StringComparer.OrdinalIgnoreCase);
        foreach (var condition in conditions)
        {
            _conditions.TryAdd(condition.TriggerTypeId, condition);
        }
    }

    public ITriggerStateCondition? Find(string triggerTypeId) =>
        string.IsNullOrWhiteSpace(triggerTypeId) ? null : _conditions.GetValueOrDefault(triggerTypeId);

    public IReadOnlyCollection<string> EvaluableTriggerTypeIds => _conditions.Keys;
}

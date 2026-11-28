namespace Reeve.Infrastructure.Automations.Triggers;

public interface ITriggerStateCondition
{
    string TriggerTypeId { get; }

    bool DescribesState(IReadOnlyDictionary<string, string> config);

    ValueTask<bool?> IsSatisfiedAsync(IReadOnlyDictionary<string, string> config, CancellationToken cancellationToken);
}

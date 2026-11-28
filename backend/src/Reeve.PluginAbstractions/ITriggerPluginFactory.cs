using ReeveWorkflow.Abstractions;

namespace Reeve.PluginAbstractions;

public interface ITriggerPluginFactory
{
    string TriggerTypeId { get; }
    string DisplayName { get; }
    string Description { get; }
    IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; }

    /// <summary>The envelope this trigger type fires with, declared so the expression editor can offer
    /// <c>${trigger.&lt;field&gt;}</c> before the automation has ever run.</summary>
    IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => [];

    ITriggerPlugin Create(IReadOnlyDictionary<string, string> config);
}

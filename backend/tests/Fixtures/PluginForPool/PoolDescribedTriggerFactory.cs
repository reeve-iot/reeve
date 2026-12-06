using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolDescribedTriggerFactory : ITriggerPluginFactory
{
    public const string Id = "pool-fixture.described-trigger";

    public string TriggerTypeId => Id;

    public string DisplayName => "Described trigger";

    public string Description => "Sets every member the description carries.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new("Host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "Where it listens"),
        new("Token", "Token", PluginConfigFieldType.Password, true, true, null, null),
        new("Mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
        {
            Options = [new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta")],
        },
    ];

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema =>
    [
        new("deviceId", "String", "The device that fired."),
        new("level", "Number", "How strong it was."),
    ];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException("Fixture: described only.");
}

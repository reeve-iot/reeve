namespace PluginForPool;

public sealed class FlowFacadeActions : IFixtureFacadeActions
{
    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["flow.counter"] = _ => Task.FromResult<object?>(FixtureFlowStatics.Counter),
    };
}

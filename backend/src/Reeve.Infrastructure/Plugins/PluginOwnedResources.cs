namespace Reeve.Infrastructure.Plugins;

internal interface IPluginOwnedResources
{
    IReadOnlyCollection<object> OwnedResources { get; }
}

internal sealed class PluginSubFacadeBag : Dictionary<Type, object>, IPluginOwnedResources
{
    private readonly List<object> owned = [];
    public IReadOnlyCollection<object> OwnedResources => owned;
    public void Own(object value) => owned.Add(value);
    public void AddOwned(Type key, object value)
    {
        this[key] = value;
        owned.Add(value);
    }
}

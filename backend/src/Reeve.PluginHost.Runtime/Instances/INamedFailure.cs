namespace Reeve.PluginHost.Instances;

internal interface INamedFailure
{
    string Name { get; }

    bool IsNameGeneral { get; }
}

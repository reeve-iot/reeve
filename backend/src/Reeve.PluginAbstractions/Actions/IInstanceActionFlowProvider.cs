namespace Reeve.PluginAbstractions.Actions;

/// <summary>Implemented by a running plugin that exposes one or more <see cref="IInstanceActionFlow"/>s; the
/// host enumerates these to build the instance's action menu. Implemented by the PLUGIN INSTANCE, not <see cref="Configuration.IConfigFlowFactory"/>, since an action flow operates against the live instance.</summary>
public interface IInstanceActionFlowProvider
{
    /// <summary>The action flows this plugin instance exposes. May be empty.</summary>
    IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows { get; }
}

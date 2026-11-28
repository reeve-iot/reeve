namespace Reeve.PluginAbstractions;

/// <summary>Lets a plugin's own parts, such as an alert subscriber, reach the running output instances of the same
/// plugin type.</summary>
/// <remarks>The host vends one per facade, bound to the plugin type that facade belongs to: the type of the instance,
/// or the type the package manifest declares for a type-level part. It never returns an instance of another plugin
/// type, a second type exported from the same assembly included; the parts of an assembly installed without a manifest
/// belong to its file name and find nothing. Another plugin type is reached through <see cref="IPeerPluginInvoke"/>.</remarks>
public interface IOutputPluginLocator
{
    /// <summary>Returns the running output instances of the caller's own plugin type on this replica.</summary>
    IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins();
}

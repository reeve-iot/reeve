using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public static class PluginCapabilities
{
    public static T? Of<T>(IReevePlugin? plugin)
        where T : class =>
        plugin is IPluginCapabilitySource source ? source.TryGetCapability<T>() : plugin as T;

    public static T? Of<T>(IPluginFactory? factory)
        where T : class =>
        factory is IPluginCapabilitySource source ? source.TryGetCapability<T>() : factory as T;

    public static bool Has<T>(IReevePlugin? plugin)
        where T : class =>
        Of<T>(plugin) is not null;
}

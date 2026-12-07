using System.Reflection;
using System.Reflection.Metadata;

namespace Reeve.PluginPackaging.Loading;

internal static class FrameworkTypeCaches
{
    private const string Owner = "System.Text.Json";

    internal static void Release()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(assembly.GetName().Name, Owner, StringComparison.Ordinal))
                continue;

            foreach (var handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
            {
                handler.HandlerType
                    .GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])
                    ?.Invoke(null, [null]);
            }
        }
    }
}

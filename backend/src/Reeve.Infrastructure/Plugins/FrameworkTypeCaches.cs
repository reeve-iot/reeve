using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

internal static class FrameworkTypeCaches
{
    private const string Owner = "System.Text.Json";
    private static int warned;

    internal static void Release(ILogger logger)
    {
        var cleared = false;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(assembly.GetName().Name, Owner, StringComparison.Ordinal))
                continue;

            foreach (var handler in assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
            {
                try
                {
                    var clear = handler.HandlerType
                        .GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])]);
                    if (clear is null)
                        continue;

                    clear.Invoke(null, [null]);
                    cleared = true;
                }
                catch (Exception)
                {
                }
            }
        }

        if (!cleared && Interlocked.Exchange(ref warned, 1) == 0)
            logger.LogWarning("The System.Text.Json cache-clearing handler was not found or failed, so a replaced plugin's types stay cached until the framework prunes them.");
    }
}

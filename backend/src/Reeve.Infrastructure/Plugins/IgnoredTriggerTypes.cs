using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins;

internal static partial class IgnoredTriggerTypes
{
    public static void Warn(ILogger logger, NativePluginEntry entry)
    {
        if (entry.Declared.Parts.Triggers.Count == 0)
        {
            return;
        }

        var triggerTypeIds = string.Join(", ", entry.Declared.Parts.Triggers.Select(trigger => trigger?.TriggerTypeId));
        LogIgnored(logger, entry.PluginTypeId, entry.Version, PoolCallLimits.CutMessage(triggerTypeIds));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin type '{PluginTypeId}' {Version} declares the trigger types [{TriggerTypeIds}], which are ignored because a plugin cannot provide trigger types. Automation triggers of these types never fire.")]
    private static partial void LogIgnored(ILogger logger, string pluginTypeId, string? version, string triggerTypeIds);
}

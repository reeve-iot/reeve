using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginSettingsKey
{
    private const string TypePrefix = "plugin:";

    internal static readonly int MaxPluginTypeIdLength = IntegrationSetting.MaxKeyLength - TypePrefix.Length;

    internal static string ForType(string pluginTypeId)
    {
        var typeId = pluginTypeId.Trim().ToLowerInvariant();
        if (typeId.Length > MaxPluginTypeIdLength)
        {
            throw new PluginPermissionDeniedException(PluginPermissions.Settings,
                $"a plugin type id longer than {MaxPluginTypeIdLength} characters has no settings key");
        }
        return TypePrefix + typeId;
    }
}

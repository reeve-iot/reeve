namespace Reeve.Application.Plugins;

public sealed class PluginWorkloadsNotCreatedException(string pluginTypeId, string? detail)
    : Exception($"The plugin instance was not created: the containers of '{pluginTypeId}' could not be created, so its deployment values "
        + $"cannot be stored ({detail ?? "no reason was given"}). Remove the cause and create it again, or create it without these values.");

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginRecordsUnreadableException(Exception inner)
    : Exception("The plugin installation records could not be read; the boot stops rather than guess which version was installed.", inner);

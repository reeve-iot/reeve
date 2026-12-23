namespace Reeve.PluginHost.Facade;

internal sealed class HostLimitReachedException(string message) : InvalidOperationException(message);

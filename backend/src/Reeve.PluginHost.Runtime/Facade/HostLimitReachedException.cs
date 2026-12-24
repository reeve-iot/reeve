namespace Reeve.PluginHost.Facade;

internal sealed class HostLimitReachedException(string message, string? resource, string? limit) : InvalidOperationException(message)
{
    public string? Resource { get; } = resource;

    public string? Limit { get; } = limit;
}

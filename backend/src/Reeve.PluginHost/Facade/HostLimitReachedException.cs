using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class HostLimitReachedException(string fallbackMessage, IReadOnlyDictionary<string, string> data)
    : InvalidOperationException(MessageOf(fallbackMessage, data))
{
    private static string MessageOf(string fallbackMessage, IReadOnlyDictionary<string, string> data) =>
        data.TryGetValue(HostFaultData.Resource, out var resource) && data.TryGetValue(HostFaultData.Limit, out var limit)
            ? $"The instance reached its limit of {limit} {resource}."
            : fallbackMessage;
}

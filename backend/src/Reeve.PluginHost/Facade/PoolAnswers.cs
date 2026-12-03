using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal static class PoolAnswers
{
    public static T Read<T>(JsonElement element, string target)
    {
        try
        {
            return PoolContractJson.FromElement<T>(element);
        }
        catch (PoolCallException exception)
        {
            throw Malformed(exception.Message, target);
        }
    }

    public static Exception Malformed(string message, string target) =>
        HostCalls.ToPluginException(new PoolCallException(PoolCallCodes.MalformedResponse, message), target);
}

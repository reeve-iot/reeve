using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal static class PluginFailures
{
    public static PoolCallException ToCallException(Exception exception) =>
        exception switch
        {
            PoolCallException call => call,
            NotSupportedException => new PoolCallException(PluginCallCodes.PluginNotSupported, exception.Message),
            PluginHolderUnavailableException => new PoolCallException(PluginCallCodes.PluginForwardedAgain, exception.Message),
            ArgumentException => new PoolCallException(PluginCallCodes.PluginArgumentInvalid, PluginFailureText.Describe(exception)),
            _ => new PoolCallException(PluginCallCodes.PluginFailed, PluginFailureText.Describe(exception)),
        };

    public static PoolCallException RegistrationFailed(Type registration, Exception exception) =>
        new(PluginCallCodes.FactoryFailed, $"The registration {registration.FullName} failed: {PluginFailureText.MessageOf(exception.GetBaseException())}");

    public static PoolCallException ToCommandException(Exception exception)
    {
        var data = new Dictionary<string, string> { [PluginCallData.ExceptionType] = PluginFailureText.NameOf(exception) };
        return exception switch
        {
            PoolCallException or NotSupportedException or PluginHolderUnavailableException => ToCallException(exception),
            ArgumentException => new PoolCallException(PluginCallCodes.PluginArgumentInvalid, PluginFailureText.MessageOf(exception), data),
            _ => new PoolCallException(PluginCallCodes.PluginFailed, PluginFailureText.MessageOf(exception), data),
        };
    }
}

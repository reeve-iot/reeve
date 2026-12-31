using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginHost.Loading;

internal sealed class AssemblyCode(Assembly assembly, PluginLoadContext context) : IPluginCode
{
    public IPluginFactory Factory(string pluginTypeId) => PoolFactoryScan.Find(assembly, pluginTypeId);

    public IReadOnlyList<T> Registrations<T>()
        where T : class =>
        TypesOf<T>().Select(PoolFactoryScan.Construct<T>).ToArray();

    public IReadOnlyList<PluginAlertSubscriber> AlertSubscribers() =>
        TypesOf<ISystemAlertSubscriber>().Select(type => new PluginAlertSubscriber(type.FullName!, host => Subscribe(type, host))).ToArray();

    public InstanceCapabilities CapabilitiesOf(IReevePlugin plugin) =>
        PluginContracts.Of(plugin, PluginAssemblyVersion.Of(plugin.GetType().Assembly));

    public void Retire() => context.Retire();

    internal IReadOnlyList<Type> TypesOf<T>() => PoolFactoryScan.TypesAssignableTo(assembly, typeof(T));

    private static ISystemAlertSubscriber Subscribe(Type type, IPluginHostServices host)
    {
        var provider = new SubscriberServices(host);
        try
        {
            return (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(provider, type);
        }
        catch (Exception exception) when (!ReachedPluginCode(exception, type) || IsLoadFailure(exception))
        {
            var cause = exception.GetBaseException();
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The alert subscriber {type.FullName} cannot be constructed ({PluginFailureText.Describe(cause)}).");
        }
    }

    private static bool IsLoadFailure(Exception exception) =>
        exception.GetBaseException() is FileNotFoundException or FileLoadException or BadImageFormatException;

    private static bool ReachedPluginCode(Exception exception, Type type)
    {
        var context = AssemblyLoadContext.GetLoadContext(type.Assembly);
        return new StackTrace(exception).GetFrames().Any(frame => frame.GetMethod()?.Module.Assembly is { } declaring
            && AssemblyLoadContext.GetLoadContext(declaring) == context);
    }

    private sealed class SubscriberServices(IPluginHostServices host) : IServiceProvider
    {
        private readonly PoolSubscriberLoggerFactory loggerFactory = new(host.Logger);

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IPluginHostServices))
            {
                return host;
            }

            if (serviceType == typeof(ILoggerFactory))
            {
                return loggerFactory;
            }

            return serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>)
                ? Activator.CreateInstance(typeof(PoolSubscriberLogger<>).MakeGenericType(serviceType.GenericTypeArguments[0]), host.Logger)
                : null;
        }
    }
}

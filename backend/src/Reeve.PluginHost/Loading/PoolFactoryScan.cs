using System.Reflection;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Loading;

public static class PoolFactoryScan
{
    public static IPluginFactory Find(Assembly assembly, string pluginTypeId)
    {
        var exported = new List<string>();
        foreach (var factory in Factories(assembly))
        {
            var exportedId = ReadId(factory);
            if (string.Equals(exportedId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            {
                return factory;
            }

            exported.Add(exportedId);
        }

        var names = exported.Count == 0 ? "none" : string.Join(", ", exported);
        throw new PoolCallException(
            PluginCallCodes.TypeNotFound,
            $"The assembly {assembly.GetName().Name} exports no plugin type '{pluginTypeId}'. Exported types: {names}.");
    }

    public static IPluginFactory? FindOrNone(Assembly assembly, string pluginTypeId) =>
        TypesAssignableTo(assembly, typeof(IPluginRegistration)).Length == 0 ? null : Find(assembly, pluginTypeId);

    public static IReadOnlyList<IWorkflowBlockFactory> BlockFactories(Assembly assembly)
    {
        var factories = new List<IWorkflowBlockFactory>();
        foreach (var type in TypesAssignableTo(assembly, typeof(IWorkflowBlockRegistration)))
        {
            factories.AddRange(Run(type, () => ((IWorkflowBlockRegistration)Activator.CreateInstance(type)!).GetWorkflowBlockFactories().ToArray()));
        }

        return factories;
    }

    public static IReadOnlyList<ITriggerPluginFactory> TriggerFactories(Assembly assembly)
    {
        var factories = new List<ITriggerPluginFactory>();
        foreach (var type in TypesAssignableTo(assembly, typeof(ITriggerPluginRegistration)))
        {
            factories.AddRange(Run(type, () => ((ITriggerPluginRegistration)Activator.CreateInstance(type)!).GetTriggerPluginFactories().ToArray()));
        }

        return factories;
    }

    public static IReadOnlyList<Type> AlertSubscriberTypes(Assembly assembly) =>
        TypesAssignableTo(assembly, typeof(ISystemAlertSubscriber));

    internal static T Construct<T>(Type type)
        where T : class =>
        Run(type, () => (T)Activator.CreateInstance(type)!);

    internal static Type[] TypesAssignableTo(Assembly assembly, Type contract)
    {
        try
        {
            return assembly.GetTypes()
                .Where(type => type is { IsAbstract: false, IsInterface: false } && contract.IsAssignableFrom(type))
                .ToArray();
        }
        catch (ReflectionTypeLoadException exception)
        {
            throw new PoolCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly {assembly.GetName().Name} has types that cannot be loaded: {exception.LoaderExceptions.FirstOrDefault()?.Message}");
        }
    }

    private static List<IPluginFactory> Factories(Assembly assembly)
    {
        var registrations = new List<IPluginFactory>();
        foreach (var type in TypesAssignableTo(assembly, typeof(IPluginRegistration)))
        {
            registrations.AddRange(Run(type, () => ((IPluginRegistration)Activator.CreateInstance(type)!).GetPluginFactories().ToArray()));
        }

        return registrations;
    }

    private static TResult Run<TResult>(Type type, Func<TResult> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The registration {type.FullName} failed: {exception.GetBaseException().Message}");
        }
    }

    private static string ReadId(IPluginFactory factory)
    {
        try
        {
            return factory.PluginTypeId;
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The factory {factory.GetType().FullName} failed to report its type id: {exception.GetBaseException().Message}");
        }
    }
}

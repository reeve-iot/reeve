using System.Reflection;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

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

    private static List<IPluginFactory> Factories(Assembly assembly)
    {
        var registrations = new List<IPluginFactory>();
        foreach (var type in RegistrationTypes(assembly))
        {
            try
            {
                var registration = (IPluginRegistration)Activator.CreateInstance(type)!;
                registrations.AddRange(registration.GetPluginFactories());
            }
            catch (Exception exception)
            {
                throw new PoolCallException(
                    PluginCallCodes.FactoryFailed,
                    $"The registration {type.FullName} failed: {exception.GetBaseException().Message}");
            }
        }

        return registrations;
    }

    private static Type[] RegistrationTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes()
                .Where(type => type is { IsAbstract: false, IsInterface: false } && typeof(IPluginRegistration).IsAssignableFrom(type))
                .ToArray();
        }
        catch (ReflectionTypeLoadException exception)
        {
            throw new PoolCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly {assembly.GetName().Name} has types that cannot be loaded: {exception.LoaderExceptions.FirstOrDefault()?.Message}");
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

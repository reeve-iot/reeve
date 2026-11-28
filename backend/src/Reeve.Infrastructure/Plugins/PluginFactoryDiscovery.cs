using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginFactoryDiscovery
{
    internal sealed record TypeCensus(IReadOnlyList<Type> RegistrationTypes, IReadOnlyList<Type> FactoryTypes)
    {
        public IReadOnlyList<Type> Types { get; init; } = [];

        public string? PartialLoad { get; init; }

        public bool DeclaresFactoriesWithoutRegistration => FactoryTypes.Count > 0 && RegistrationTypes.Count == 0;

        public IReadOnlyList<string> FactoryTypeNames =>
            FactoryTypes.Select(t => t.FullName ?? t.Name).ToList();
    }

    internal sealed record Scan(IReadOnlyList<IPluginFactory> Factories, TypeCensus Census, IReadOnlyList<string> RegistrationFailures);

    internal static TypeCensus CensusTypes(Assembly assembly, string assemblyPath, ILogger logger)
    {
        var (allTypes, partialLoad) = LoadTypes(assembly, assemblyPath, logger);

        return new TypeCensus(
            allTypes.Where(t => !t.IsAbstract && !t.IsInterface && typeof(IPluginRegistration).IsAssignableFrom(t)).ToList(),
            allTypes.Where(t => !t.IsAbstract && !t.IsInterface && typeof(IPluginFactory).IsAssignableFrom(t)).ToList())
        {
            Types = allTypes,
            PartialLoad = partialLoad,
        };
    }

    internal static IEnumerable<Type> PartTypes<TPart>(IReadOnlyList<Type> types) =>
        types.Where(t => !t.IsAbstract && !t.IsInterface && typeof(TPart).IsAssignableFrom(t));

    internal static BootOnlyPartKinds BootOnlyPartKindsOf(IReadOnlyList<Type> types)
    {
        var kinds = BootOnlyPartKinds.None;
        if (PartTypes<IWorkflowBlockRegistration>(types).Any())
            kinds |= BootOnlyPartKinds.WorkflowBlocks;
        if (PartTypes<ITriggerPluginRegistration>(types).Any())
            kinds |= BootOnlyPartKinds.Triggers;
        if (PartTypes<ISystemAlertSubscriber>(types).Any())
            kinds |= BootOnlyPartKinds.AlertSubscribers;
        return kinds;
    }

    internal static bool IsBootOnlyPartType(Type type) => BootOnlyPartKindsOf([type]) != BootOnlyPartKinds.None;

    internal static Scan ScanAssembly(Assembly assembly, string assemblyPath, ILogger logger)
    {
        var census = CensusTypes(assembly, assemblyPath, logger);
        var factories = new List<IPluginFactory>();
        var registrationFailures = new List<string>();

        foreach (var registrationType in census.RegistrationTypes)
        {
            IReadOnlyCollection<IPluginFactory>? exported = null;
            try
            {
                if (Activator.CreateInstance(registrationType) is IPluginRegistration registration)
                    exported = registration.GetPluginFactories();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Plugin registration '{Type}' in '{Assembly}' could not be activated; skipping it.",
                    registrationType.FullName, assemblyPath);
                registrationFailures.Add($"registration '{registrationType.FullName}' threw {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            foreach (var factory in exported ?? [])
            {
                if (factory is not null)
                    factories.Add(factory);
            }
        }

        if (census.DeclaresFactoriesWithoutRegistration)
        {
            logger.LogWarning(
                "Plugin assembly '{Assembly}' declares IPluginFactory implementation(s) [{Factories}] but no "
                + "IPluginRegistration, so the host cannot reach them and this assembly contributes no plugin "
                + "type. Add a class implementing IPluginRegistration whose GetPluginFactories() returns them, "
                + "and re-install the plugin.",
                assemblyPath, string.Join(", ", census.FactoryTypeNames));
        }
        else if (census.RegistrationTypes.Count > 0 && factories.Count < census.FactoryTypes.Count)
        {
            logger.LogInformation(
                "Plugin assembly '{Assembly}' declares {DeclaredCount} IPluginFactory type(s) but its "
                + "registration(s) export {ExportedCount}. Any factory not exported is invisible to the host.",
                assemblyPath, census.FactoryTypes.Count, factories.Count);
        }

        return new Scan(factories, census, registrationFailures);
    }

    private static readonly ConcurrentDictionary<(string Path, Guid Mvid), byte> PartialLoadsLogged = new();

    private static (IReadOnlyList<Type> Types, string? PartialLoad) LoadTypes(Assembly assembly, string assemblyPath, ILogger logger)
    {
        try
        {
            return (assembly.GetTypes(), null);
        }
        catch (ReflectionTypeLoadException ex)
        {
            var loaded = ex.Types.OfType<Type>().ToArray();
            if (PartialLoadsLogged.TryAdd((assemblyPath, assembly.ManifestModule.ModuleVersionId), 0))
            {
                logger.LogWarning(ex,
                    "Partial type-load for plugin assembly '{Assembly}'; proceeding with the {Count} types that did load.",
                    assemblyPath, loaded.Length);
            }

            var cause = ex.LoaderExceptions.FirstOrDefault(e => e is not null)?.Message ?? ex.Message;
            return (loaded, $"partial type load: {ex.Types.Length - loaded.Length} type(s) could not be loaded ({cause})");
        }
    }
}

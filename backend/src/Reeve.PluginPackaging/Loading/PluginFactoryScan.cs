using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginPackaging.Loading;

[RequiresUnreferencedCode("Scans and loads plugin assemblies by reflection.")]
public static partial class PluginFactoryScan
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
        throw new PluginLoadException(
            PluginLoadCodes.TypeNotFound,
            $"The assembly {assembly.GetName().Name} exports no plugin type '{pluginTypeId}'. Exported types: {names}.");
    }

    public static IReadOnlyList<string> TypeIds(Assembly assembly) =>
        Factories(assembly).Select(ReadId).ToList();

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

    public static T Construct<T>(Type type)
        where T : class =>
        Run(type, () => (T)Activator.CreateInstance(type)!);

    public static void ReportPartialLoad(Assembly assembly, ILogger logger)
    {
        try
        {
            assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            var cause = exception.LoaderExceptions.FirstOrDefault(loader => loader is not null) is { } loader ? PluginExceptionText.MessageOf(loader) : exception.Message;
            LogPartialTypeLoad(
                logger,
                exception.Types.Count(type => type is null),
                assembly.GetName().Name,
                PluginExceptionText.Cut(cause).Replace("\r", "\\r").Replace("\n", "\\n"));
        }
    }

    public static Type[] TypesAssignableTo(Assembly assembly, Type contract)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types.OfType<Type>().ToArray();
            if (types.Length == 0)
            {
                throw new PluginLoadException(
                    PluginLoadCodes.AssemblyNotLoadable,
                    $"The assembly {assembly.GetName().Name} has types that cannot be loaded: {(exception.LoaderExceptions.FirstOrDefault() is { } loader ? PluginExceptionText.MessageOf(loader) : exception.Message)}");
            }
        }

        return types
            .Where(type => type is { IsAbstract: false, IsInterface: false } && contract.IsAssignableFrom(type))
            .ToArray();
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
            throw RegistrationFailed(type, exception);
        }
    }

    public static PluginLoadException RegistrationFailed(Type registration, Exception exception) =>
        new(PluginLoadCodes.FactoryFailed, $"The registration {registration.FullName} failed: {PluginExceptionText.MessageOf(exception.GetBaseException())}");

    internal static bool LogIfNotLoadable(PluginLoadException exception, ILogger logger)
    {
        if (exception.Code == PluginLoadCodes.AssemblyNotLoadable && exception.InnerException is { } cause)
        {
            LogNotLoadable(logger, cause, exception.Message);
        }

        return false;
    }

    private static string ReadId(IPluginFactory factory)
    {
        try
        {
            return factory.PluginTypeId;
        }
        catch (Exception exception)
        {
            throw new PluginLoadException(
                PluginLoadCodes.FactoryFailed,
                $"The factory {factory.GetType().FullName} failed to report its type id: {PluginExceptionText.MessageOf(exception.GetBaseException())}");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Refusal}")]
    private static partial void LogNotLoadable(ILogger logger, Exception exception, string refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "partial type load: {Count} type(s) could not be loaded in {Assembly} ({Cause})")]
    private static partial void LogPartialTypeLoad(ILogger logger, int count, string? assembly, string cause);
}

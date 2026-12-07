using System.Reflection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Loading;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Loading;

public static partial class PoolFactoryScan
{
    public static IPluginFactory Find(Assembly assembly, string pluginTypeId) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.Find(assembly, pluginTypeId));

    public static IReadOnlyList<string> TypeIds(Assembly assembly) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.TypeIds(assembly));

    public static IPluginFactory? FindOrNone(Assembly assembly, string pluginTypeId) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.FindOrNone(assembly, pluginTypeId));

    public static IReadOnlyList<IWorkflowBlockFactory> BlockFactories(Assembly assembly) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.BlockFactories(assembly));

    public static IReadOnlyList<ITriggerPluginFactory> TriggerFactories(Assembly assembly) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.TriggerFactories(assembly));

    public static IReadOnlyList<Type> AlertSubscriberTypes(Assembly assembly) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.AlertSubscriberTypes(assembly));

    internal static PluginLoadContext Open(string assemblyPath, string name) =>
        PoolLoadFailures.Translate(() => PluginLoadContext.Open(assemblyPath, name));

    internal static Assembly LoadAssembly(PluginLoadContext context, string assemblyPath) =>
        PoolLoadFailures.Translate(() => context.LoadPluginAssembly(assemblyPath));

    internal static T Construct<T>(Type type)
        where T : class =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.Construct<T>(type));

    internal static void ReportPartialLoad(Assembly assembly, ILogger logger) =>
        PluginFactoryScan.ReportPartialLoad(assembly, logger);

    internal static Type[] TypesAssignableTo(Assembly assembly, Type contract) =>
        PoolLoadFailures.Translate(() => PluginFactoryScan.TypesAssignableTo(assembly, contract));

    internal static PoolCallException RegistrationFailed(Type registration, Exception exception) =>
        PoolLoadFailures.ToCall(PluginFactoryScan.RegistrationFailed(registration, exception));

    internal static bool LogIfNotLoadable(PoolCallException exception, ILogger logger)
    {
        if (exception.Code == PluginCallCodes.AssemblyNotLoadable && exception.InnerException is { } cause)
        {
            LogNotLoadable(logger, cause, exception.Message);
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Refusal}")]
    private static partial void LogNotLoadable(ILogger logger, Exception exception, string refusal);
}

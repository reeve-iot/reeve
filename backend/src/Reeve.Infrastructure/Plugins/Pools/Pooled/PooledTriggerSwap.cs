using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PooledTriggerSwap
{
    private readonly IReadOnlyList<PooledTriggerFactory> factories;
    private readonly TriggerPluginRegistry registry;
    private readonly AutomationTriggerReloader reloader;
    private readonly ILogger logger;

    public PooledTriggerSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<PooledTriggerFactory> factories,
        TriggerPluginRegistry registry,
        AutomationTriggerReloader reloader,
        ILogger logger)
    {
        PluginTypeId = pluginTypeId;
        Version = version;
        this.factories = factories;
        this.registry = registry;
        this.reloader = reloader;
        this.logger = logger;
    }

    public string PluginTypeId { get; }

    public string? Version { get; }

    public bool Complete(IReadOnlyList<ActivationCall> calls, string? hostFailure, RegistryCommit commit)
    {
        if (ActivationShortfall.Of(calls, hostFailure, Version) is { } shortfall)
        {
            logger.LogWarning(
                "Native hot-install: the trigger types of '{PluginTypeId}' {Version} are not registered: {Shortfall}.",
                PluginTypeId, Version, PoolCallLimits.CutMessage(shortfall));
            return false;
        }

        var registered = new List<string>();
        var removed = 0;
        if (!commit(() => (registered, removed) = Write()))
        {
            LogNativeHotInstallTriggerType(logger, PluginTypeId, Version);
            return false;
        }

        foreach (var triggerTypeId in registered)
        {
            reloader.RequestTypeRestartHere(triggerTypeId);
        }

        if (registered.Count > 0 || removed > 0)
        {
            reloader.RequestSyncHere();
        }

        return true;
    }

    private (List<string> Registered, int Removed) Write()
    {
        var registered = new List<string>();
        foreach (var factory in factories)
        {
            if (registry.TryRegisterOwned(PluginTypeId, factory, out var refused))
            {
                registered.Add(factory.TriggerTypeId);
                continue;
            }

            logger.LogError(
                "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other trigger types are registered.",
                PoolCallLimits.CutMessage(factory.TriggerTypeId), PluginTypeId, refused);
        }

        var removed = 0;
        foreach (var held in registry.OwnedBy(PluginTypeId))
        {
            if (!registered.Contains(held, StringComparer.OrdinalIgnoreCase) && registry.Unregister(held))
            {
                removed++;
            }
        }

        return (registered, removed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Native hot-install: the trigger type swap of '{PluginTypeId}' {Version} was superseded by a newer install; its trigger types stay as they are.")]
    private static partial void LogNativeHotInstallTriggerType(ILogger logger, string pluginTypeId, string? version);
}

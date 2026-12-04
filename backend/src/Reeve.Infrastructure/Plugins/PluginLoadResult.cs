using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Discovery;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed record PluginLoadResult(
    PluginBootFactories Factories,
    DiscoveryMatcherIndex MatcherIndex,
    IReadOnlyList<IWorkflowBlockRegistration> WorkflowBlockRegistrations,
    IReadOnlyList<PluginAlertSubscriberType> SystemAlertSubscriberTypes,
    IReadOnlyList<ITriggerPluginRegistration> TriggerPluginRegistrations,
    IReadOnlySet<string> InstancelessPluginTypeIds)
{
    public IReadOnlyList<Pools.Pooled.PooledPartsOwner> PooledPartsOwners { get; init; } = [];
}

internal sealed record PluginAlertSubscriberType(
    Type Type,
    string OwnerPluginTypeId,
    PluginManifestPermissions RequestedFallback)
{
    private readonly string? name;

    public string Name
    {
        get => name ?? Type.FullName ?? Type.Name;
        init => name = value;
    }

    internal Pools.Pooled.PooledPartsOwner? Pooled { get; init; }
}

internal sealed class PluginBootFactories(IReadOnlyDictionary<string, IPluginFactory> factories)
{
    private IReadOnlyDictionary<string, IPluginFactory>? _factories = factories;

    public static PluginBootFactories None => new(new Dictionary<string, IPluginFactory>());

    public IReadOnlyDictionary<string, IPluginFactory> Take() =>
        Interlocked.Exchange(ref _factories, null)
        ?? throw new InvalidOperationException("The boot factories were already handed to the registry.");
}

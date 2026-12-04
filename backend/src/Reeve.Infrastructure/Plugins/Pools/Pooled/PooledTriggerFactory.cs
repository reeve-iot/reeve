using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledTriggerServices;

internal sealed class PooledTriggerFactory : ITriggerPluginFactory
{
    private readonly TriggerTypeDescriptor descriptor;
    private readonly IReadOnlyCollection<TriggerPayloadField> firePayloadSchema;

    public PooledTriggerFactory(PooledPartsOwner owner, TriggerTypeDescriptor descriptor, PooledTriggerServices services)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(services);
        Owner = owner;
        this.descriptor = descriptor;
        Services = services;
        firePayloadSchema = descriptor.FirePayloadSchema
            .Select(field => new TriggerPayloadField(field.Name, field.Type, field.Description))
            .ToArray();
    }

    public PooledPartsOwner Owner { get; }

    public PooledTriggerServices Services { get; }

    public string TriggerTypeId => descriptor.TriggerTypeId;

    public string DisplayName => descriptor.DisplayName;

    public string Description => descriptor.Description;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => descriptor.ConfigurationSchema;

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => firePayloadSchema;

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new UnavailableTrigger();

    private sealed class UnavailableTrigger : ITriggerPlugin
    {
        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A trigger of a plugin type that runs in a pool cannot be armed yet.");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

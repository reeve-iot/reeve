using System.Collections.Concurrent;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations;

public sealed class TriggerPluginRegistry
{
    private readonly ConcurrentDictionary<string, ITriggerPluginFactory> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    public TriggerPluginRegistry(
        IEnumerable<ITriggerPluginFactory> factories,
        IEnumerable<ITriggerPluginRegistration> registrations)
    {
        foreach (var factory in factories)
        {
            Register(factory);
        }

        foreach (var registration in registrations)
        {
            foreach (var factory in registration.GetTriggerPluginFactories())
            {
                Register(factory);
            }
        }
    }

    public void Register(ITriggerPluginFactory factory) =>
        _factories[factory.TriggerTypeId] = factory;

    public bool Unregister(string triggerTypeId) => _factories.TryRemove(triggerTypeId, out _);

    public IReadOnlyCollection<ITriggerPluginFactory> GetAll() => _factories.Values.ToArray();

    public ITriggerPluginFactory? Find(string triggerTypeId) =>
        _factories.TryGetValue(triggerTypeId, out var factory) ? factory : null;
}

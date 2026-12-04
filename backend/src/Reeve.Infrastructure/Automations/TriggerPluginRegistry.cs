using System.Collections.Concurrent;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations;

public sealed class TriggerPluginRegistry
{
    private readonly ConcurrentDictionary<string, ITriggerPluginFactory> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _writes = new();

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

    public void Register(ITriggerPluginFactory factory)
    {
        lock (_writes)
        {
            if (_owners.TryGetValue(factory.TriggerTypeId, out var holder))
            {
                throw new InvalidOperationException($"The trigger type id '{factory.TriggerTypeId}' is registered by the plugin type '{holder}'.");
            }

            _factories[factory.TriggerTypeId] = factory;
        }
    }

    public bool TryRegisterOwned(string ownerPluginTypeId, ITriggerPluginFactory factory, out string? refusal)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerPluginTypeId);
        ArgumentNullException.ThrowIfNull(factory);
        lock (_writes)
        {
            var triggerTypeId = factory.TriggerTypeId;
            if (_factories.ContainsKey(triggerTypeId))
            {
                if (!_owners.TryGetValue(triggerTypeId, out var holder))
                {
                    refusal = $"the trigger type id '{triggerTypeId}' is registered without an owner (built in, WASM or in process)";
                    return false;
                }

                if (!string.Equals(holder, ownerPluginTypeId, StringComparison.OrdinalIgnoreCase))
                {
                    refusal = $"the trigger type id '{triggerTypeId}' is registered by the plugin type '{holder}'";
                    return false;
                }
            }

            _factories[triggerTypeId] = factory;
            _owners[triggerTypeId] = ownerPluginTypeId;
            refusal = null;
            return true;
        }
    }

    public bool Unregister(string triggerTypeId)
    {
        lock (_writes)
        {
            _owners.Remove(triggerTypeId);
            return _factories.TryRemove(triggerTypeId, out _);
        }
    }

    public IReadOnlyList<string> UnregisterOwned(string ownerPluginTypeId)
    {
        lock (_writes)
        {
            var removed = new List<string>();
            foreach (var (triggerTypeId, holder) in _owners.ToArray())
            {
                if (string.Equals(holder, ownerPluginTypeId, StringComparison.OrdinalIgnoreCase)
                    && _factories.TryRemove(triggerTypeId, out _))
                {
                    _owners.Remove(triggerTypeId);
                    removed.Add(triggerTypeId);
                }
            }

            return removed;
        }
    }

    internal IReadOnlyList<string> OwnedBy(string ownerPluginTypeId)
    {
        lock (_writes)
        {
            return _owners
                .Where(pair => string.Equals(pair.Value, ownerPluginTypeId, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .ToArray();
        }
    }

    public IReadOnlyCollection<ITriggerPluginFactory> GetAll() => _factories.Values.ToArray();

    public ITriggerPluginFactory? Find(string triggerTypeId) =>
        _factories.TryGetValue(triggerTypeId, out var factory) ? factory : null;
}

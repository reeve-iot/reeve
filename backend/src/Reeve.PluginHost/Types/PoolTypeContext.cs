using System.Reflection;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;

namespace Reeve.PluginHost.Types;

internal sealed class PoolTypeContext(string pluginTypeId, string assemblySha256, string assemblyPath, PoolPluginLoadContext loadContext)
{
    private readonly object gate = new();
    private readonly Dictionary<Type, object> registrations = [];
    private Assembly? assembly;
    private IPluginFactory? factory;

    public string PluginTypeId => pluginTypeId;

    public string AssemblySha256 => assemblySha256;

    public IPluginFactory Factory
    {
        get
        {
            lock (gate)
            {
                var loaded = assembly ?? throw new InvalidOperationException($"The assembly of the type {pluginTypeId} is not loaded.");
                return factory ??= PoolFactoryScan.Find(loaded, pluginTypeId);
            }
        }
    }

    internal int OpenScopes { get; set; }

    internal bool Superseded { get; set; }

    internal bool Detached { get; set; }

    public void Load()
    {
        lock (gate)
        {
            assembly ??= loadContext.LoadPluginAssembly(assemblyPath);
        }
    }

    public IReadOnlyList<T> Registrations<T>()
        where T : class
    {
        lock (gate)
        {
            if (registrations.TryGetValue(typeof(T), out var created))
            {
                return (IReadOnlyList<T>)created;
            }

            var loaded = assembly ?? throw new InvalidOperationException($"The assembly of the type {pluginTypeId} is not loaded.");
            var made = PoolFactoryScan.TypesAssignableTo(loaded, typeof(T)).Select(PoolFactoryScan.Construct<T>).ToArray();
            registrations.Add(typeof(T), made);
            return made;
        }
    }

    internal void Retire() => loadContext.Retire();
}

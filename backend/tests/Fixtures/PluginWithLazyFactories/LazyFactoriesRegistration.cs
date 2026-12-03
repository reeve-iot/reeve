using System.Collections;
using Reeve.PluginAbstractions;

namespace PluginWithLazyFactories;

public sealed class LazyFactoriesRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => new FaultingCollection();

    private sealed class FaultingCollection : IReadOnlyCollection<IPluginFactory>
    {
        public int Count => 1;

        public IEnumerator<IPluginFactory> GetEnumerator() => throw new InvalidOperationException("Fixture: enumerating the factories throws.");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

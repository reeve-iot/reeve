using Reeve.Application.Configuration;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public sealed class ObjectStorageProviderCatalog
{
    private static readonly ObjectStorageConfig BuiltInOnly = new([ObjectStorageProviderDefinition.BuiltInDatabase]);

    private readonly Lock gate = new();
    private volatile ObjectStorageConfig? installed;

    public ObjectStorageProviderCatalog(IConfigView<ObjectStorageConfig> stored, IManagedFeatures managed)
    {
        if (managed.Keys.Contains(FeatureKeys.ObjectStorage)) return;
        stored.Changed += () => InstallStored(stored);
        InstallStored(stored);
    }

    public ObjectStorageConfig Current => installed ?? BuiltInOnly;

    public ObjectStorageProviderDefinition? Find(string name) => Current.Find(name);

    internal void Install(ObjectStorageConfig config) => installed = config;

    internal static ObjectStorageConfig Compose(IEnumerable<ObjectStorageProviderDefinition> providers)
    {
        var composed = new List<ObjectStorageProviderDefinition> { ObjectStorageProviderDefinition.BuiltInDatabase };
        composed.AddRange(providers
            .Where(p => p.Kind != ObjectStorageProviderKind.Database && p.Name != ObjectStorageProviderNames.Database)
            .OrderBy(p => p.Name, StringComparer.Ordinal));
        return new ObjectStorageConfig(composed);
    }

    private void InstallStored(IConfigView<ObjectStorageConfig> stored)
    {
        lock (gate)
        {
            if (stored.TryGet() is { } config) Install(config);
        }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

internal sealed class KeyedBackendResolver(IServiceProvider scope, MigrationStatusCache cache, IEnumerable<string> names) : IObjectStorageBackendResolver
{
    private readonly IReadOnlySet<string> _names = names.ToHashSet(StringComparer.Ordinal);

    public IObjectStorageBackend Resolve() =>
        ResolveByName(cache.ActiveBackend)
            ?? throw new InvalidOperationException($"The active object-storage provider '{cache.ActiveBackend}' has no definition.");

    public IObjectStorageBackend? ResolveByName(string backendName) =>
        string.IsNullOrEmpty(backendName) ? null : scope.GetKeyedService<IObjectStorageBackend>(backendName);

    public IReadOnlySet<string> RegisteredBackendNames => _names;
}

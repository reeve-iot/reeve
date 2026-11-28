using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

internal static class TestObjectStorageHelpers
{
    public static MigrationStatusCache CreateInactiveCache()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new MigrationStatusCache(services.GetRequiredService<IServiceScopeFactory>());
    }

    public sealed class FixedBackendResolver : IObjectStorageBackendResolver
    {
        private readonly IObjectStorageBackend _backend;

        public FixedBackendResolver(IObjectStorageBackend backend, string name = "db")
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            RegisteredBackendNames = new HashSet<string>(new[] { name }, StringComparer.Ordinal);
        }

        public IObjectStorageBackend Resolve() => _backend;
        public IObjectStorageBackend? ResolveByName(string backendName) =>
            RegisteredBackendNames.Contains(backendName) ? _backend : null;

        public IReadOnlySet<string> RegisteredBackendNames { get; }
    }

    public sealed class FixedBackendGate : IObjectStorageGate
    {
        private readonly IObjectStorageBackend _backend;

        public FixedBackendGate(IObjectStorageBackend backend)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        public bool MigrationActive { get; set; }

        public IObjectStorageBackend CurrentBackendHint => _backend;

        public Task<ObjectStorageLease> EnterAsync(bool mutating, CancellationToken ct)
        {
            if (mutating && MigrationActive)
            {
                throw new ObjectStorageMigrationInProgressException();
            }

            return Task.FromResult(new ObjectStorageLease(_backend, owned: null, ownedContext: null, mutating));
        }
    }

    public static ObjectStorageProvider CreateProvider(IObjectStorageBackend backend) =>
        new(new FixedBackendGate(backend));
}

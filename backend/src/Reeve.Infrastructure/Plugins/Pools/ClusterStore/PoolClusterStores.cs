using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.Infrastructure.OrleansStore;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolClusterStores(IOptions<OrleansDatabaseOptions> database, ILoggerFactory loggers) : IAsyncDisposable
{
    private const string Invariant = "Npgsql";

    private const string StorageName = "pool";

    private readonly Lazy<NpgsqlDataSource> dataSource = new(() => NpgsqlDataSource.Create(database.Value.ConnectionString!));

    private readonly Lazy<IServiceProvider> orleans = new(() => new ServiceCollection().AddSerializer().BuildServiceProvider());

    private readonly ConcurrentDictionary<string, Lazy<Task<AdoNetClusteringTable>>> membership = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Lazy<Task<AdoNetGrainStorage>>> storage = new(StringComparer.Ordinal);

    public Task<AdoNetClusteringTable> MembershipAsync(PoolScope scope) => Shared(membership, scope.PoolId, () => CreateMembershipAsync(scope));

    public Task<AdoNetGrainStorage> StorageAsync(PoolScope scope) => Shared(storage, scope.PoolId, () => CreateStorageAsync(scope));

    internal bool Holds(string poolId) => membership.ContainsKey(poolId) || storage.ContainsKey(poolId);

    private void Evict(string poolId)
    {
        membership.TryRemove(poolId, out _);
        storage.TryRemove(poolId, out _);
    }

    public void Retain(IReadOnlySet<string> poolIds)
    {
        foreach (var poolId in membership.Keys.Concat(storage.Keys).Where(poolId => !poolIds.Contains(poolId)).Distinct(StringComparer.Ordinal).ToList())
        {
            Evict(poolId);
        }
    }

    public async Task PurgeStorageAsync(PoolScope scope, CancellationToken cancellationToken)
    {
        await using var command = dataSource.Value.CreateCommand($"DELETE FROM {OrleansDatabaseOptions.SchemaName}.OrleansStorage WHERE ServiceId = $1");
        command.Parameters.AddWithValue(scope.ServiceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => dataSource.IsValueCreated ? dataSource.Value.DisposeAsync() : ValueTask.CompletedTask;

    private static async Task<T> Shared<T>(ConcurrentDictionary<string, Lazy<Task<T>>> cache, string poolId, Func<Task<T>> create)
    {
        var entry = cache.GetOrAdd(poolId, _ => new Lazy<Task<T>>(create));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            cache.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(poolId, entry));
            throw;
        }
    }

    private async Task<AdoNetClusteringTable> CreateMembershipAsync(PoolScope scope)
    {
        var table = new AdoNetClusteringTable(
            orleans.Value,
            Options.Create(new ClusterOptions { ClusterId = scope.ClusterId, ServiceId = scope.ServiceId }),
            Options.Create(new AdoNetClusteringSiloOptions { Invariant = Invariant, DataSource = dataSource.Value }),
            loggers.CreateLogger<AdoNetClusteringTable>());
        await table.InitializeMembershipTableAsync(false, CancellationToken.None).ConfigureAwait(false);
        return table;
    }

    private async Task<AdoNetGrainStorage> CreateStorageAsync(PoolScope scope)
    {
        var options = new AdoNetGrainStorageOptions
        {
            Invariant = Invariant,
            DataSource = dataSource.Value,
            GrainStorageSerializer = new PoolOpaqueStorageSerializer(),
        };
        new DefaultAdoNetGrainStorageOptionsHashPickerConfigurator().PostConfigure(StorageName, options);
        var grainStorage = new AdoNetGrainStorage(
            orleans.Value.GetRequiredService<IActivatorProvider>(),
            loggers.CreateLogger<AdoNetGrainStorage>(),
            Options.Create(options),
            Options.Create(new ClusterOptions { ClusterId = scope.ClusterId, ServiceId = scope.ServiceId }),
            StorageName);
        var lifecycle = new StartedSiloLifecycle();
        grainStorage.Participate(lifecycle);
        await lifecycle.StartAsync(CancellationToken.None).ConfigureAwait(false);
        return grainStorage;
    }
}

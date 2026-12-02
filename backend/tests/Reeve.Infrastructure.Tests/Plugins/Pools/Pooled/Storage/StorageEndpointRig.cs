using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Storage;

internal sealed class StorageEndpointRig : IAsyncDisposable
{
    private StorageEndpointRig(long maxObjectSizeBytes, int maxBytesPerRead)
    {
        Storage = new InMemoryObjectStorage(maxObjectSizeBytes, maxBytesPerRead, Clock);
        Handles = new PooledHandles(Clock, NullLogger<PooledHandles>.Instance);
        Instances = new PooledInstances([Handles], NullLogger<PooledInstances>.Instance);
        Pair = new SessionPair();
        new StorageHostEndpoints(new HostEndpoints(Instances, NullLogger<HostEndpoints>.Instance), Handles).Register(Pair.A, ReplicaId);
        Binding = BindInstance(Storage);
    }

    public FakeTimeProvider Clock { get; } = new();

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public InMemoryObjectStorage Storage { get; }

    public PooledHandles Handles { get; }

    public PooledInstances Instances { get; }

    public SessionPair Pair { get; }

    public PooledBinding Binding { get; }

    public Guid InstanceId => Binding.InstanceId;

    public static async Task<StorageEndpointRig> StartAsync(long maxObjectSizeBytes = 50L * 1024 * 1024, int maxBytesPerRead = int.MaxValue, Action<SessionPair>? beforeStart = null)
    {
        var rig = new StorageEndpointRig(maxObjectSizeBytes, maxBytesPerRead);
        beforeStart?.Invoke(rig.Pair);
        await rig.Pair.StartAsync();
        return rig;
    }

    public PooledBinding BindInstance(IObjectStorage? storage)
    {
        var host = Substitute.For<IPluginHostServices>();
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage!);
        host.TryGet<IObjectStorageAccess>().Returns(storage is null ? null : access);

        var binding = new PooledBinding(Guid.NewGuid(), ReplicaId, host);
        Instances.Bind(binding);
        return binding;
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo) =>
        Pair.B.CallAsync(target, request, requestInfo, responseInfo, null, null, CancellationToken.None);

    public Task<StorageFlagResponse> ExistsAsync(string key, Guid? instanceId = null) =>
        CallAsync(StorageTargets.Exists, new StorageKeyRequest(instanceId ?? InstanceId, key), PoolStorageJson.Default.StorageKeyRequest, PoolStorageJson.Default.StorageFlagResponse);

    public Task<StorageReadOpenResponse> ReadOpenAsync(string key, Guid? instanceId = null) =>
        CallAsync(StorageTargets.ReadOpen, new StorageKeyRequest(instanceId ?? InstanceId, key), PoolStorageJson.Default.StorageKeyRequest, PoolStorageJson.Default.StorageReadOpenResponse);

    public Task<StorageChunkResponse> ReadNextAsync(Guid handleId, Guid? instanceId = null) =>
        CallAsync(StorageTargets.ReadNext, new StorageHandleRequest(instanceId ?? InstanceId, handleId), PoolStorageJson.Default.StorageHandleRequest, PoolStorageJson.Default.StorageChunkResponse);

    public Task<StorageListResponse> ListOpenAsync(string? prefix = null, Guid? instanceId = null) =>
        CallAsync(StorageTargets.ListOpen, new StorageListOpenRequest(instanceId ?? InstanceId, prefix), PoolStorageJson.Default.StorageListOpenRequest, PoolStorageJson.Default.StorageListResponse);

    public Task<StorageListResponse> ListNextAsync(Guid handleId, Guid? instanceId = null) =>
        CallAsync(StorageTargets.ListNext, new StorageHandleRequest(instanceId ?? InstanceId, handleId), PoolStorageJson.Default.StorageHandleRequest, PoolStorageJson.Default.StorageListResponse);

    public Task<PoolEmpty> CloseAsync(Guid handleId, Guid? instanceId = null) =>
        CallAsync(StorageTargets.Close, new StorageHandleRequest(instanceId ?? InstanceId, handleId), PoolStorageJson.Default.StorageHandleRequest, PoolProtocolJson.Default.PoolEmpty);

    public async ValueTask DisposeAsync()
    {
        await Pair.DisposeAsync();
        await Handles.DisposeAsync();
    }
}

using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledScopeHostCallTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly DateTimeOffset Stamp = DateTimeOffset.UnixEpoch;

    private static IIntegrationSettingsStore GrantSettings(IPluginHostServices host, IIntegrationSettingsStore? shared = null)
    {
        var access = Substitute.For<ISettingsStoreAccess>();
        var store = shared ?? Substitute.For<IIntegrationSettingsStore>();
        access.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IIntegrationSettingsStore, CancellationToken, Task>>()(store, call.Arg<CancellationToken>()));
        host.TryGet<ISettingsStoreAccess>().Returns(access);
        return store;
    }

    private static void GrantStorage(IPluginHostServices host, IObjectStorage storage)
    {
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.TryGet<IObjectStorageAccess>().Returns(access);
    }

    private static Task<JsonElement> SaveSettingAsync(ScopeRig rig, Guid bindingId, Guid subjectId, string value) =>
        rig.HostCallAsync(
            SettingsTargets.ValueSave,
            new SettingsValueSaveRequest(subjectId, "integration", "setting", JsonSerializer.SerializeToElement(value), Stamp),
            PoolPluginJson.Default.SettingsValueSaveRequest,
            bindingId);

    private static Task<JsonElement> OpenUploadAsync(ScopeRig rig, Guid bindingId, Guid subjectId) =>
        rig.HostCallAsync(
            StorageTargets.WriteOpen,
            new StorageWriteOpenRequest(subjectId, "key", null, false),
            PoolStorageJson.Default.StorageWriteOpenRequest,
            bindingId);

    private static Task<JsonElement> WriteChunkAsync(ScopeRig rig, Guid bindingId, Guid subjectId, Guid handleId) =>
        rig.HostCallAsync(
            StorageTargets.WriteChunk,
            new StorageWriteChunkRequest(subjectId, handleId, [1, 2, 3]),
            PoolStorageJson.Default.StorageWriteChunkRequest,
            bindingId);

    private static Guid HandleOf(JsonElement opened) =>
        opened.Deserialize(PoolStorageJson.Default.StorageWriteOpenResponse)!.HandleId;

    private static PooledBinding BindInstance(ScopeRig rig, Guid instanceId, IPluginHostServices host)
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, ScopeRig.TypeId, instanceId, rig.Replica.ReplicaId, host);
        rig.Bindings.Bind(binding);
        return binding;
    }

    [Fact]
    public async Task A_type_scope_reaches_a_granted_facade_and_is_refused_an_ungranted_one()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var subjectId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        var store = GrantSettings(fakes.Host);
        fakes.Host.TryGet<IDeviceReadAccess>().Returns((IDeviceReadAccess?)null);
        var scope = await rig.OpenAsync(rig.RequestFor(fakes.Host, subjectId: subjectId));

        await SaveSettingAsync(rig, scope.BindingId, subjectId, "written");
        var read = () => rig.HostCallAsync(DeviceTargets.Get, new DevicesGetRequest(subjectId, Guid.NewGuid()), PoolPluginJson.Default.DevicesGetRequest, scope.BindingId);

        var refused = await read.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        await store.Received(1).SaveValueAsync<JsonElement>("integration", "setting", Arg.Is<JsonElement>(value => value.GetString() == "written"), Stamp, Arg.Any<CancellationToken>());
        await store.ReceivedWithAnyArgs(1).SaveValueAsync<JsonElement>(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_type_scope_that_names_an_instance_s_id_cannot_use_that_instance_s_handle()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var storage = new InMemoryObjectStorage();
        var instanceId = Guid.NewGuid();
        var instanceHost = PoolHostFakes.Create();
        GrantStorage(instanceHost.Host, storage);
        var instance = BindInstance(rig, instanceId, instanceHost.Host);
        var handleId = HandleOf(await OpenUploadAsync(rig, instance.BindingId, instanceId));
        var scopeHost = PoolHostFakes.Create();
        GrantStorage(scopeHost.Host, storage);
        var scope = await rig.OpenAsync(rig.RequestFor(scopeHost.Host));

        var underScope = () => WriteChunkAsync(rig, scope.BindingId, instanceId, handleId);

        var refused = await underScope.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Handles.Count<object>(instance).Should().Be(1);
        await WriteChunkAsync(rig, instance.BindingId, instanceId, handleId);
        rig.Bindings.Unbind(instance);
    }

    [Fact]
    public async Task A_closed_scope_s_late_host_call_cannot_touch_a_new_scope_of_the_same_subject()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var subjectId = Guid.NewGuid();
        var firstHost = PoolHostFakes.Create();
        var store = GrantSettings(firstHost.Host);
        var secondHost = PoolHostFakes.Create();
        GrantSettings(secondHost.Host, store);
        var first = await rig.OpenAsync(rig.RequestFor(firstHost.Host, subjectId: subjectId));
        await ScopeRig.CloseAsync(first);
        var second = await rig.OpenAsync(rig.RequestFor(secondHost.Host, subjectId: subjectId));
        await SaveSettingAsync(rig, second.BindingId, subjectId, "second");

        var late = () => SaveSettingAsync(rig, first.BindingId, subjectId, "first");

        var refused = await late.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        await store.ReceivedWithAnyArgs(1).SaveValueAsync<JsonElement>(default!, default!, default, default, default);
        await store.Received(1).SaveValueAsync<JsonElement>("integration", "setting", Arg.Is<JsonElement>(value => value.GetString() == "second"), Stamp, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Losing_the_replica_releases_a_scope_s_storage_handle_once()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var subjectId = Guid.NewGuid();
        var host = PoolHostFakes.Create();
        GrantStorage(host.Host, new InMemoryObjectStorage());
        var scope = await rig.OpenAsync(rig.RequestFor(host.Host, subjectId: subjectId));
        var binding = rig.Bindings.Find(scope.BindingId, rig.Replica.ReplicaId)!;
        await OpenUploadAsync(rig, scope.BindingId, subjectId);
        var counted = new CountedHandle();
        rig.Handles.Open(binding, counted, closeWhenIdle: false);
        rig.Handles.Count<object>(binding).Should().Be(2);
        var observed = new ObservedReplicas(rig.Directory);
        using var recovery = new PoolLossRecovery(observed, rig.Bindings, Substitute.For<IPluginInstanceManager>(), rig.Sessions, Substitute.For<IPoolLossOutage>(), NullLogger<PoolLossRecovery>.Instance);
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);

        await rig.LosePoolAsync();
        await rig.PassGraceAsync();
        await counted.Disposed.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        await ScopeRig.CloseAsync(scope);

        counted.DisposeCalls.Should().Be(1);
        rig.Handles.Count<object>(binding).Should().Be(0);
        rig.Cleanup.Calls.Should().ContainSingle(unbound => unbound.BindingId == scope.BindingId);
        scope.Ended.IsCancellationRequested.Should().BeTrue();
    }

    private sealed class CountedHandle : IAsyncDisposable
    {
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposeCalls;

        public Task Disposed => disposed.Task;

        public int DisposeCalls => Volatile.Read(ref disposeCalls);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCalls);
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

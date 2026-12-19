using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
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
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class HostEndpointsBindingTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private const string Probe = "test.binding.probe";

    private const string ProbeInstancesOnly = "test.binding.probe-instances-only";

    [Fact]
    public async Task A_host_call_is_resolved_by_the_binding_in_its_meta()
    {
        await using var rig = await Rig.StartAsync();
        var first = rig.Bind(Guid.NewGuid());
        var second = rig.Bind(Guid.NewGuid());

        await rig.CallAsync(first, Probe, new InstanceRef(first.Binding.SubjectId), PoolPluginJson.Default.InstanceRef);

        rig.Probed.Should().ContainSingle().Which.Should().BeSameAs(first.Binding);
        second.Binding.Should().NotBeSameAs(first.Binding);
    }

    [Fact]
    public async Task A_call_whose_request_names_another_subject_than_its_binding_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var first = rig.Bind(Guid.NewGuid());
        var second = rig.Bind(Guid.NewGuid());

        var call = () => rig.CallAsync(first, Probe, new InstanceRef(second.Binding.SubjectId), PoolPluginJson.Default.InstanceRef);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Probed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_binding_is_refused_by_a_target_that_accepts_only_instances()
    {
        await using var rig = await Rig.StartAsync();
        var subject = Guid.NewGuid();
        var type = rig.BindType(subject);

        var call = () => rig.CallAsync(type, ProbeInstancesOnly, new InstanceRef(subject), PoolPluginJson.Default.InstanceRef);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        rig.Probed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_binding_reaches_a_target_that_accepts_any_kind()
    {
        await using var rig = await Rig.StartAsync();
        var subject = Guid.NewGuid();
        var type = rig.BindType(subject);

        await rig.CallJsonAsync(type.Binding, BaselineTargets.Audit, JsonSerializer.SerializeToElement(new AuditRequest(subject, "created", "device", null, null, null), PoolPluginJson.Default.AuditRequest));
        await rig.CallAsync(type, Probe, new InstanceRef(subject), PoolPluginJson.Default.InstanceRef);

        rig.Probed.Should().ContainSingle().Which.Should().BeSameAs(type.Binding);
    }

    [Fact]
    public async Task An_instance_binding_reaches_a_target_that_accepts_only_instances()
    {
        await using var rig = await Rig.StartAsync();
        var subject = Guid.NewGuid();
        var instance = rig.Bind(subject);

        await rig.CallAsync(instance, ProbeInstancesOnly, new InstanceRef(subject), PoolPluginJson.Default.InstanceRef);

        rig.Probed.Should().ContainSingle().Which.Should().BeSameAs(instance.Binding);
    }

    [Fact]
    public async Task Two_bindings_with_one_subject_hold_separate_handles()
    {
        await using var rig = await Rig.StartAsync();
        var subject = Guid.NewGuid();
        var instance = rig.Bind(subject);
        var type = rig.BindType(subject);
        var opened = await rig.CallAsync(instance, StorageTargets.WriteOpen, new StorageWriteOpenRequest(subject, "key", null, false), PoolStorageJson.Default.StorageWriteOpenRequest, PoolStorageJson.Default.StorageWriteOpenResponse);

        var underType = () => rig.CallAsync(type, StorageTargets.WriteChunk, new StorageWriteChunkRequest(subject, opened.HandleId, [1, 2, 3]), PoolStorageJson.Default.StorageWriteChunkRequest);

        (await underType.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        rig.Handles.Count<object>(instance.Binding).Should().Be(1);
        rig.Bindings.Unbind(type.Binding);
        rig.Handles.Count<object>(instance.Binding).Should().Be(1);
        await rig.CallAsync(instance, StorageTargets.WriteChunk, new StorageWriteChunkRequest(subject, opened.HandleId, [1, 2, 3]), PoolStorageJson.Default.StorageWriteChunkRequest);
    }

    [Fact]
    public async Task A_call_with_the_binding_of_a_replaced_copy_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        var second = rig.Bind(instanceId);
        await rig.CallAsync(second, Probe, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef);

        var refusals = new List<Func<Task>>
        {
            () => rig.CallAsync(first, Probe, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef),
            () => rig.CallAsync(first, StorageTargets.WriteOpen, new StorageWriteOpenRequest(instanceId, "key", null, false), PoolStorageJson.Default.StorageWriteOpenRequest, PoolStorageJson.Default.StorageWriteOpenResponse),
            () => rig.CallAsync(first, CacheTargets.Get, new CacheGetRequest(instanceId, "key"), PoolPluginJson.Default.CacheGetRequest, PoolPluginJson.Default.CacheValueResponse),
        };

        foreach (var refusal in refusals)
        {
            (await refusal.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        }

        rig.Handles.Count<object>(second.Binding).Should().Be(0);
        second.Cache.ReceivedCalls().Should().BeEmpty();
        first.Cache.ReceivedCalls().Should().BeEmpty();
        rig.Probed.Should().ContainSingle().Which.Should().BeSameAs(second.Binding);
    }

    [Fact]
    public async Task A_call_without_a_binding_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var copy = rig.Bind(instanceId);

        var call = () => rig.CallWithMetaAsync(null, Probe, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Probed.Should().BeEmpty();
        copy.Binding.Should().NotBeNull();
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("A1B2C3D4-E5F6-4708-9A1B-2C3D4E5F6071")]
    public async Task A_call_whose_binding_is_not_a_guid_is_refused(string text)
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var copy = rig.Bind(instanceId);
        var meta = new Dictionary<string, string> { [PoolRequestMeta.Binding] = text };

        var call = () => rig.CallWithMetaAsync(meta, Probe, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Probed.Should().BeEmpty();
        copy.Binding.Should().NotBeNull();
    }

    private sealed class Copy(PooledBinding binding, InMemoryObjectStorage storage, Reeve.PluginAbstractions.IPluginDistributedCache cache)
    {
        public PooledBinding Binding { get; } = binding;

        public InMemoryObjectStorage Storage { get; } = storage;

        public Reeve.PluginAbstractions.IPluginDistributedCache Cache { get; } = cache;
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SessionPair pair = new();
        private readonly FakeTimeProvider clock = new();
        private readonly PoolReplicaId replicaId = PoolReplicaId.New();
        private readonly List<PooledBinding> bound = [];
        private readonly List<PooledBinding> probed = [];

        private Rig()
        {
            var replica = new PoolReplica(PoolIds.Default, replicaId, Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            var replicas = Substitute.For<IPoolReplicas>();
            replicas.Find(replicaId).Returns(replica);
            Handles = new PooledHandles(clock, NullLogger<PooledHandles>.Instance);
            Bindings = new PooledBindings([Handles], NullLogger<PooledBindings>.Instance);
            var endpoints = new HostEndpoints(Bindings, NullLogger<HostEndpoints>.Instance);
            new StorageHostEndpoints(endpoints, Handles).Register(pair.A, replicaId);
            new DataHostEndpoints(endpoints).Register(pair.A, replicaId);
            new BaselineHostEndpoints(endpoints).Register(pair.A, replicaId);
            endpoints.Handle(pair.A, replicaId, Probe, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, RecordProbe);
            endpoints.Handle(pair.A, replicaId, ProbeInstancesOnly, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, RecordProbe, BindingKinds.Instance);
        }

        public PooledHandles Handles { get; }

        public IReadOnlyList<PooledBinding> Probed
        {
            get
            {
                lock (probed)
                {
                    return [.. probed];
                }
            }
        }

        public PooledBindings Bindings { get; }

        public PoolReplicaId ReplicaId => replicaId;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            await rig.pair.StartAsync();
            return rig;
        }

        public Copy Bind(Guid instanceId) => Bind(PooledBindingKind.Instance, instanceId);

        public Copy BindType(Guid subjectId) => Bind(PooledBindingKind.Type, subjectId);

        private Task<PoolEmpty> RecordProbe(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken)
        {
            lock (probed)
            {
                probed.Add(binding);
            }

            return Task.FromResult(new PoolEmpty());
        }

        private Copy Bind(PooledBindingKind kind, Guid instanceId)
        {
            var storage = new InMemoryObjectStorage(timeProvider: clock);
            var storageAccess = Substitute.For<IObjectStorageAccess>();
            storageAccess.Storage.Returns(storage);
            var cache = Substitute.For<Reeve.PluginAbstractions.IPluginDistributedCache>();
            var host = Substitute.For<IPluginHostServices>();
            host.TryGet<IObjectStorageAccess>().Returns(storageAccess);
            host.TryGet<IDeviceReadAccess>().Returns(Substitute.For<IDeviceReadAccess>());
            host.TryGet<Reeve.PluginAbstractions.IPluginDistributedCache>().Returns(cache);
            var binding = new PooledBinding(kind, "fixture.plugin", instanceId, replicaId, host);
            Bindings.Bind(binding);
            bound.Add(binding);
            return new Copy(binding, storage, cache);
        }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            Copy copy,
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo) =>
            CallWithMetaAsync(BindingMeta.Of(copy.Binding), target, request, requestInfo, responseInfo);

        public Task CallAsync<TRequest>(Copy copy, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo) =>
            CallWithMetaAsync(BindingMeta.Of(copy.Binding), target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty);

        public Task CallJsonAsync(PooledBinding binding, string target, JsonElement payload) =>
            pair.B.CallAsync(target, payload, null, BindingMeta.Of(binding), CancellationToken.None).WaitAsync(Guard);

        public Task<TResponse> CallWithMetaAsync<TRequest, TResponse>(
            IReadOnlyDictionary<string, string>? meta,
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo) =>
            pair.B.CallAsync(target, request, requestInfo, responseInfo, null, meta, CancellationToken.None).WaitAsync(Guard);

        public async ValueTask DisposeAsync()
        {
            await pair.DisposeAsync();
            foreach (var binding in bound)
            {
                Bindings.Unbind(binding);
            }

            await Handles.DisposeAsync();
        }
    }
}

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
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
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

    private static readonly OAuthRefreshContext FirstContext = new("https://first.example/token", "first-client", "first-secret");
    private static readonly OAuthRefreshContext SecondContext = new("https://second.example/token", "second-client", "second-secret");

    private const string Probe = "test.binding.probe";

    private const string ProbeInstancesOnly = "test.binding.probe-instances-only";

    public static TheoryData<string> InstanceOnlyTargets =>
    [
        LeaseTargets.Acquire,
        LeaseTargets.Check,
        LeaseTargets.Release,
        LeaseTargets.HolderCommand,
        LeaseTargets.HolderTypedCommand,
        LeaseTargets.HolderResync,
        OAuthTargets.RefreshContextSet,
        OAuthTargets.RefreshContextClear,
        FeedTargets.Subscribe,
        FeedTargets.Unsubscribe,
    ];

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

    [Theory]
    [MemberData(nameof(InstanceOnlyTargets))]
    public async Task A_type_binding_is_refused_by_the_lease_holder_refresh_context_and_feed_targets(string target)
    {
        await using var rig = await Rig.StartAsync();
        var subject = Guid.NewGuid();
        var type = rig.BindType(subject);

        var call = () => rig.CallJsonAsync(type.Binding, target, PayloadFor(target, subject));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        rig.Leases.HeldBy(type.Binding).Should().Be(0);
        rig.Handles.Count<PooledFeedSubscription>(type.Binding).Should().Be(0);
        PluginOAuthRefreshContexts.TryGet(subject, out _).Should().BeFalse();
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

    private static JsonElement PayloadFor(string target, Guid subject) => target switch
    {
        LeaseTargets.Acquire => JsonSerializer.SerializeToElement(new LeaseAcquireRequest(subject, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest),
        LeaseTargets.Check => JsonSerializer.SerializeToElement(new LeaseCheckRequest(subject, ["lease-1"]), PoolLeaseJson.Default.LeaseCheckRequest),
        LeaseTargets.Release => JsonSerializer.SerializeToElement(new LeaseReleaseRequest(subject, "lease-1"), PoolLeaseJson.Default.LeaseReleaseRequest),
        LeaseTargets.HolderCommand => JsonSerializer.SerializeToElement(new HolderRawCommandRequest(subject, "bridge-1", "0xabc", "toggle", "{}"), PoolLeaseJson.Default.HolderRawCommandRequest),
        LeaseTargets.HolderTypedCommand => JsonSerializer.SerializeToElement(
            new HolderTypedCommandRequest(subject, "bridge-1", "0xabc", DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.on", true))),
            PoolLeaseJson.Default.HolderTypedCommandRequest),
        LeaseTargets.HolderResync => JsonSerializer.SerializeToElement(new HolderResyncRequest(subject, "bridge-1"), PoolLeaseJson.Default.HolderResyncRequest),
        OAuthTargets.RefreshContextSet => JsonSerializer.SerializeToElement(new OAuthRefreshContextSetRequest(subject, FirstContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest),
        OAuthTargets.RefreshContextClear => JsonSerializer.SerializeToElement(new InstanceRef(subject), PoolPluginJson.Default.InstanceRef),
        FeedTargets.Subscribe => JsonSerializer.SerializeToElement(new FeedSubscribeRequest(subject, Guid.NewGuid(), FeedKind.State), PoolFeedJson.Default.FeedSubscribeRequest),
        FeedTargets.Unsubscribe => JsonSerializer.SerializeToElement(new FeedUnsubscribeRequest(subject, Guid.NewGuid()), PoolFeedJson.Default.FeedUnsubscribeRequest),
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };

    [Fact]
    public async Task A_call_with_the_binding_of_a_replaced_copy_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        var second = rig.Bind(instanceId);
        await rig.CallAsync(second, OAuthTargets.RefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        var refusals = new List<Func<Task>>
        {
            () => rig.CallAsync(first, LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse),
            () => rig.CallAsync(first, StorageTargets.WriteOpen, new StorageWriteOpenRequest(instanceId, "key", null, false), PoolStorageJson.Default.StorageWriteOpenRequest, PoolStorageJson.Default.StorageWriteOpenResponse),
            () => rig.CallAsync(first, FeedTargets.Subscribe, new FeedSubscribeRequest(instanceId, Guid.NewGuid(), FeedKind.State), PoolFeedJson.Default.FeedSubscribeRequest),
            () => rig.CallAsync(first, OAuthTargets.RefreshContextClear, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef),
            () => rig.CallAsync(first, CacheTargets.Get, new CacheGetRequest(instanceId, "key"), PoolPluginJson.Default.CacheGetRequest, PoolPluginJson.Default.CacheValueResponse),
        };

        foreach (var refusal in refusals)
        {
            (await refusal.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        }

        rig.Leases.HeldBy(second.Binding).Should().Be(0);
        rig.Leases.HeldBy(first.Binding).Should().Be(0);
        rig.Handles.Count<object>(second.Binding).Should().Be(0);
        rig.Handles.Count<PooledFeedSubscription>(second.Binding).Should().Be(0);
        second.Cache.ReceivedCalls().Should().BeEmpty();
        first.Cache.ReceivedCalls().Should().BeEmpty();
        PluginOAuthRefreshContexts.TryGet(instanceId, out var kept).Should().BeTrue();
        kept.Should().Be(SecondContext);
    }

    [Fact]
    public async Task The_bound_copy_is_served()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var copy = rig.Bind(instanceId);

        var acquired = await rig.CallAsync(copy, LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);

        acquired.LeaseId.Should().NotBeNull();
        rig.Leases.HeldBy(copy.Binding).Should().Be(1);
    }

    [Fact]
    public async Task A_call_without_a_binding_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var copy = rig.Bind(instanceId);

        var call = () => rig.CallWithMetaAsync(null, LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Leases.HeldBy(copy.Binding).Should().Be(0);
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

        var call = () => rig.CallWithMetaAsync(meta, LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Leases.HeldBy(copy.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_refresh_context_set_for_a_binding_that_is_no_longer_bound_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        var second = rig.Bind(instanceId);
        await rig.CallAsync(second, OAuthTargets.RefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        var late = () => PooledOAuthRefreshContexts.Set(rig.Bindings, first.Binding, FirstContext);

        late.Should().Throw<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        PluginOAuthRefreshContexts.TryGet(instanceId, out var kept).Should().BeTrue();
        kept.Should().Be(SecondContext);
    }

    [Fact]
    public async Task A_refresh_context_of_a_replaced_copy_is_gone_when_the_replacement_has_finished()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        await rig.CallAsync(first, OAuthTargets.RefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, FirstContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue();

        rig.Bind(instanceId);

        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_cleanup_of_a_replaced_copy_leaves_the_refresh_context_the_new_copy_registered_meanwhile()
    {
        var hold = new HoldingCleanup();
        await using var rig = await Rig.StartAsync(hold);
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        await rig.CallAsync(first, OAuthTargets.RefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, FirstContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);
        hold.Arm();
        var replacing = Task.Run(() => rig.Bind(instanceId));
        await hold.Entered.WaitAsync(Guard);
        var second = rig.Bindings.FindInstance(instanceId, rig.ReplicaId)!;
        second.Should().NotBeSameAs(first.Binding);

        PooledOAuthRefreshContexts.Set(rig.Bindings, second, SecondContext);
        var lateFromFirst = () => PooledOAuthRefreshContexts.Set(rig.Bindings, first.Binding, FirstContext);
        lateFromFirst.Should().Throw<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        hold.Release();
        await replacing.WaitAsync(Guard);

        PluginOAuthRefreshContexts.TryGet(instanceId, out var kept).Should().BeTrue();
        kept.Should().Be(SecondContext);
    }

    [Fact]
    public async Task The_cleanup_of_a_replaced_binding_removes_only_a_context_that_binding_owns()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        var second = rig.Bind(instanceId);
        await rig.CallAsync(second, OAuthTargets.RefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        new OAuthRefreshContextCleanup().Unbound(first.Binding);

        PluginOAuthRefreshContexts.TryGet(instanceId, out var kept).Should().BeTrue();
        kept.Should().Be(SecondContext);
        new OAuthRefreshContextCleanup().Unbound(second.Binding);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
    }

    private sealed class HoldingCleanup : IPooledBindingCleanup
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(false);
        private int armed;

        public Task Entered => entered.Task;

        public void Arm() => Volatile.Write(ref armed, 1);

        public void Release() => release.Set();

        public void Unbound(PooledBinding binding)
        {
            if (Interlocked.Exchange(ref armed, 0) == 0)
            {
                return;
            }

            entered.TrySetResult();
            if (!release.Wait(Guard))
            {
                throw new TimeoutException("The held cleanup was not released.");
            }
        }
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
        private readonly FakeHostLifetime lifetime = new();
        private readonly List<PooledBinding> bound = [];
        private readonly List<PooledBinding> probed = [];

        private Rig(IPooledBindingCleanup? extraCleanup)
        {
            var replica = new PoolReplica(PoolIds.Default, replicaId, Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            var replicas = Substitute.For<IPoolReplicas>();
            replicas.Find(replicaId).Returns(replica);
            Handles = new PooledHandles(clock, NullLogger<PooledHandles>.Instance);
            Bindings = new PooledBindings(extraCleanup is null ? [Handles, new OAuthRefreshContextCleanup()] : [extraCleanup, Handles, new OAuthRefreshContextCleanup()], NullLogger<PooledBindings>.Instance);
            var calls = new PoolCalls(() => replicas);
            Leases = new PooledLeases(calls, Options.Create(new ClusterMutexOptions()), clock, NullLogger<PooledLeases>.Instance, lifetime);
            var endpoints = new HostEndpoints(Bindings, NullLogger<HostEndpoints>.Instance);
            new LeaseHostEndpoints(endpoints, Leases).Register(pair.A, replicaId);
            new StorageHostEndpoints(endpoints, Handles).Register(pair.A, replicaId);
            new FeedHostEndpoints(endpoints, Handles, calls, clock, NullLogger<FeedHostEndpoints>.Instance).Register(pair.A, replicaId);
            new DataHostEndpoints(endpoints, Bindings).Register(pair.A, replicaId);
            new HolderHostEndpoints(endpoints).Register(pair.A, replicaId);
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

        public PooledLeases Leases { get; }

        public PoolReplicaId ReplicaId => replicaId;

        public static async Task<Rig> StartAsync(IPooledBindingCleanup? extraCleanup = null)
        {
            var rig = new Rig(extraCleanup);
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
            host.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>().Returns(ScriptedOwnership.Generating(resource => new FakeTimedLease(resource, TimeSpan.FromSeconds(27))));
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
            lifetime.Dispose();
        }
    }
}

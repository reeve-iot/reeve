using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Mutex;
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

    [Fact]
    public async Task A_call_with_the_binding_of_a_replaced_copy_is_refused()
    {
        await using var rig = await Rig.StartAsync();
        var instanceId = Guid.NewGuid();
        var first = rig.Bind(instanceId);
        var second = rig.Bind(instanceId);
        await rig.CallAsync(second, HostTargets.OAuthRefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        var refusals = new List<Func<Task>>
        {
            () => rig.CallAsync(first, LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse),
            () => rig.CallAsync(first, StorageTargets.WriteOpen, new StorageWriteOpenRequest(instanceId, "key", null, false), PoolStorageJson.Default.StorageWriteOpenRequest, PoolStorageJson.Default.StorageWriteOpenResponse),
            () => rig.CallAsync(first, FeedTargets.Subscribe, new FeedSubscribeRequest(instanceId, Guid.NewGuid(), FeedKind.State), PoolFeedJson.Default.FeedSubscribeRequest),
            () => rig.CallAsync(first, HostTargets.OAuthRefreshContextClear, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef),
            () => rig.CallAsync(first, HostTargets.CacheGet, new CacheGetRequest(instanceId, "key"), PoolPluginJson.Default.CacheGetRequest, PoolPluginJson.Default.CacheValueResponse),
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
        await rig.CallAsync(second, HostTargets.OAuthRefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        var late = () => PooledOAuthRefreshContexts.Set(rig.Instances, first.Binding, FirstContext);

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
        await rig.CallAsync(first, HostTargets.OAuthRefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, FirstContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);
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
        await rig.CallAsync(first, HostTargets.OAuthRefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, FirstContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);
        hold.Arm();
        var replacing = Task.Run(() => rig.Bind(instanceId));
        await hold.Entered.WaitAsync(Guard);
        var second = rig.Instances.Find(instanceId, rig.ReplicaId)!;
        second.Should().NotBeSameAs(first.Binding);

        PooledOAuthRefreshContexts.Set(rig.Instances, second, SecondContext);
        var lateFromFirst = () => PooledOAuthRefreshContexts.Set(rig.Instances, first.Binding, FirstContext);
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
        await rig.CallAsync(second, HostTargets.OAuthRefreshContextSet, new OAuthRefreshContextSetRequest(instanceId, SecondContext), PoolPluginJson.Default.OAuthRefreshContextSetRequest);

        new OAuthRefreshContextCleanup().Unbound(first.Binding);

        PluginOAuthRefreshContexts.TryGet(instanceId, out var kept).Should().BeTrue();
        kept.Should().Be(SecondContext);
        new OAuthRefreshContextCleanup().Unbound(second.Binding);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
    }

    private sealed class HoldingCleanup : IPooledInstanceCleanup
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

        private Rig(IPooledInstanceCleanup? extraCleanup)
        {
            var replica = new PoolReplica(PoolIds.Default, replicaId, Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            var replicas = Substitute.For<IPoolReplicas>();
            replicas.Find(replicaId).Returns(replica);
            Handles = new PooledHandles(clock, NullLogger<PooledHandles>.Instance);
            Instances = new PooledInstances(extraCleanup is null ? [Handles, new OAuthRefreshContextCleanup()] : [extraCleanup, Handles, new OAuthRefreshContextCleanup()], NullLogger<PooledInstances>.Instance);
            var calls = new PoolCalls(() => replicas);
            Leases = new PooledLeases(calls, Options.Create(new ClusterMutexOptions()), clock, NullLogger<PooledLeases>.Instance, lifetime);
            var endpoints = new HostEndpoints(Instances, NullLogger<HostEndpoints>.Instance);
            new LeaseHostEndpoints(endpoints, Leases).Register(pair.A, replicaId);
            new StorageHostEndpoints(endpoints, Handles).Register(pair.A, replicaId);
            new FeedHostEndpoints(endpoints, Handles, calls, clock, NullLogger<FeedHostEndpoints>.Instance).Register(pair.A, replicaId);
            new DataHostEndpoints(endpoints, Instances).Register(pair.A, replicaId);
        }

        public PooledHandles Handles { get; }

        public PooledInstances Instances { get; }

        public PooledLeases Leases { get; }

        public PoolReplicaId ReplicaId => replicaId;

        public static async Task<Rig> StartAsync(IPooledInstanceCleanup? extraCleanup = null)
        {
            var rig = new Rig(extraCleanup);
            await rig.pair.StartAsync();
            return rig;
        }

        public Copy Bind(Guid instanceId)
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
            var binding = new PooledBinding(instanceId, replicaId, host);
            Instances.Bind(binding);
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
                Instances.Unbind(binding);
            }

            await Handles.DisposeAsync();
            lifetime.Dispose();
        }
    }
}

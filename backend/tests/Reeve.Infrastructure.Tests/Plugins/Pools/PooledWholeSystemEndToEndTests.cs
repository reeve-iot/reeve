using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledWholeSystemEndToEndTests : IAsyncLifetime
{
    private const string FixtureAssembly = "PluginForPool";
    private const string FixtureTypeId = "pool-fixture";
    private const string Resource = "bridge-1";
    private const string ReadKey = "whole/read.bin";
    private const string UploadKey = "whole/upload.bin";
    private const string GrantedHost = "held.test";

    private static readonly TimeSpan Guard = LeaseCluster.Guard;
    private static readonly OAuthRefreshContext RefreshContext = new("https://provider.example/token", "fixture-client", "fixture-secret");

    private readonly LeaseCluster cluster = new();
    private readonly InMemoryObjectStorage storage = new();
    private readonly DeviceFeeds feeds = new(Guid.NewGuid(), PluginDeviceTypeScope.AllTypes);
    private readonly RecordingBlockedEgress blocked = new();
    private readonly List<string> gates = [];
    private readonly TaskCompletionSource releaseTarget = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim connections = new(0);
    private readonly Guid instanceId = Guid.NewGuid();
    private LoopbackTarget target = null!;
    private LeaseReplica backend = null!;
    private LeaseReplica peer = null!;
    private PooledPluginFactory factory = null!;

    public async ValueTask InitializeAsync()
    {
        storage.Seed(ReadKey, Enumerable.Range(0, 3 * 1024 * 1024).Select(index => (byte)index).ToArray());
        target = new LoopbackTarget(async socket =>
        {
            connections.Release();
            await releaseTarget.Task;
        });
        var allowlist = new TestAllowlist();
        allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        var guard = new SsrfGuard(
            Options.Create(new SsrfGuardOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist))
        {
            ResolveHost = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]),
        };
        backend = await cluster.AddReplicaAsync(
            "backend-a",
            services =>
            {
                services.RemoveAll<SsrfGuard>();
                services.AddSingleton(guard);
            },
            captureCreates: true);
        peer = await cluster.AddReplicaAsync("backend-b");
        factory = backend.FactoryOf(FixtureAssembly, FixtureTypeId);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            releaseTarget.TrySetResult();
            PoolFixtureGates.ReleaseAll(gates);
            await cluster.DisposeAsync();
        }
        finally
        {
            feeds.Dispose();
            await target.DisposeAsync();
            connections.Dispose();
        }
    }

    [Fact]
    public async Task Disposing_the_instance_releases_everything_it_held()
    {
        var held = await StartHoldingAsync();
        await AssertHeldAsync(held);

        await backend.EndPluginAsync(instanceId, held.Plugin);

        await AssertReleasedAsync(held);
    }

    [Fact]
    public async Task Killing_the_pool_releases_everything_its_instances_held()
    {
        var restarted = RestartsObserved();
        var held = await StartHoldingAsync();
        await AssertHeldAsync(held);
        var restartDelays = cluster.Time.CreatedCount(LeaseReplica.RestartDelay);

        using (var child = Process.GetProcessById(held.Replica.ProcessId))
        {
            child.Kill();
        }

        await restarted.GuardedAsync("the loss recovery to restart the bound instances");
        await AssertReleasedAsync(held);
        await cluster.Time.WaitForTimerAsync(LeaseReplica.RestartDelay, restartDelays + 1);
        await cluster.AdvanceAsync(LeaseReplica.RestartDelay);
        var next = await backend.ReplicaAsync();
        next.ReplicaId.Should().NotBe(held.Replica.ReplicaId);

        var again = await StartHoldingAsync();

        again.Replica.ReplicaId.Should().Be(next.ReplicaId);
        await AssertHeldAsync(again);
    }

    [Fact]
    public async Task Abandoning_the_replica_releases_everything_after_the_process_is_gone()
    {
        var restarted = RestartsObserved();
        var held = await StartHoldingAsync();
        await AssertHeldAsync(held);
        backend.Launcher.HoldKills();

        backend.Container.Replicas.Abandon(held.Replica.ReplicaId, "the test abandons the pool");

        await backend.Launcher.KillRequested.GuardedAsync("the supervisor to kill the abandoned pool");
        backend.Launcher.Launched.Single(process => process.ProcessId == held.Replica.ProcessId).Exited.IsCompleted
            .Should().BeFalse("the process runs until the kill is carried out");
        held.Replica.Lost.IsCancellationRequested.Should().BeFalse("Lost is raised only after the process is gone");
        await AssertHeldAsync(held);
        restarted.IsCompleted.Should().BeFalse("the instances stay bound while the process runs");

        backend.Launcher.ReleaseKills();

        await restarted.GuardedAsync("the loss recovery to restart the bound instances");
        await AssertReleasedAsync(held);
    }

    private Task RestartsObserved()
    {
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                restarted.TrySetResult();
                return Task.FromResult<CallResult>(new CallResult.Ok(null));
            });
        return restarted.Task;
    }

    private async Task<HeldInstance> StartHoldingAsync()
    {
        var replica = await backend.ReplicaAsync();
        var probe = backend.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, $"upload-{Guid.NewGuid():N}.gate");
        gates.Add(gate);
        var fakes = PoolHostFakes.Create();
        var ownership = backend.OwnershipOf(FixtureTypeId, instanceId);
        fakes.Host.Has<IPluginConnectionOwnership>().Returns(true);
        fakes.Host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        fakes.Host.Has<IObjectStorageAccess>().Returns(true);
        fakes.Host.TryGet<IObjectStorageAccess>().Returns(access);
        var read = Substitute.For<IDeviceReadAccess>();
        read.StateFeed.Returns(feeds.ScopedState);
        read.TypedStateFeed.Returns(feeds.ScopedTyped);
        fakes.Host.Has<IDeviceReadAccess>().Returns(true);
        fakes.Host.TryGet<IDeviceReadAccess>().Returns(read);
        var egressGate = new PluginEgressGate(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens([GrantedHost])), LanOnlyThroughOwnerAddresses: false),
            FixtureTypeId, instanceId, instanceId, backend.Logs.CreateLogger("gate"), new OpenEgressAlerts(), blocked, 1024 * 1024);
        fakes.Host.TryGet<PluginEgressGate>().Returns(egressGate);
        fakes.Host.Has<IHttpEgress>().Returns(true);
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["hold-lease"] = Resource,
            ["facade"] = "oauth.register,storage.open,storage.hold-upload,egress.hold",
            ["facade-arg"] = JsonSerializer.Serialize(new { instanceId, context = RefreshContext }, JsonSerializerOptions.Web),
            ["storage"] = ReadKey,
            ["upload-key"] = UploadKey,
            ["upload-gate"] = gate,
            ["feed"] = "state",
            ["http"] = $"http://{GrantedHost}:{target.Port}/",
        };
        var puts = storage.Puts.Count;
        var opened = storage.OpenedStreams.Count;

        var plugin = await backend.StartPluginAsync(factory, instanceId, config, fakes.Host);

        await probe.WaitForAsync("lease-held", "the plugin to hold its connection lease");
        await probe.WaitForAsync("upload-held", "the plugin to hold an open upload");
        await connections.WaitAsync().GuardedAsync("the pinned connection to reach its target");
        await feeds.PublishStateAsync("fixture-1", "{\"on\":true}");
        await probe.WaitForAsync("feed:fixture-1:{\"on\":true}", "the plugin to receive the state it subscribed to");
        var binding = backend.Bindings.FindInstance(instanceId, replica.ReplicaId)
            ?? throw new InvalidOperationException("The started instance is not bound to the pool replica.");
        var settings = backend.Container.Creates.Created.Last(request => request.InstanceId == instanceId).Grant.Egress
            ?? throw new InvalidOperationException("The instance was created without egress settings.");
        return new HeldInstance(
            plugin, replica, binding, probe, PluginHolderCalls.LeaseKey(FixtureTypeId, instanceId, Resource), settings, storage.Puts[puts], storage.OpenedStreams[opened]);
    }

    private async Task AssertHeldAsync(HeldInstance held)
    {
        backend.PooledLeases.HeldBy(held.Binding).Should().Be(1);
        backend.Container.Handles.Count<object>(held.Binding).Should().Be(3, "the open read, the open upload and the feed subscription");
        held.Read.Disposed.Should().BeFalse();
        feeds.State.Held.Should().Be(1);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue("the instance registered its refresh context");
        Authenticates(held).Should().BeTrue("the running instance's credential is accepted");
        backend.Container.Proxy.OpenConnections.Should().Be(1);
        held.Put.Ended.IsCompleted.Should().BeFalse();
        (await peer.OwnershipOf(FixtureTypeId, instanceId).TryAcquireAsync(Resource).GuardedAsync("replica b to try the held lease")).Should().BeNull("the lease is held");
    }

    private async Task AssertReleasedAsync(HeldInstance held)
    {
        await cluster.Observed.WhenReleasedAsync(held.LeaseKey).GuardedAsync("the lease slot to be released");
        await held.Put.Ended.GuardedAsync("the open upload to end");
        await backend.Container.Proxy.WhenIdleAsync().GuardedAsync("the proxy to close the pinned connection");
        var acquired = await peer.OwnershipOf(FixtureTypeId, instanceId).TryAcquireAsync(Resource).GuardedAsync("replica b to try the released lease");
        try
        {
            acquired.Should().NotBeNull("a second replica can take the lease");
            backend.PooledLeases.HeldBy(held.Binding).Should().Be(0);
            backend.Container.Handles.Count<object>(held.Binding).Should().Be(0);
            await held.Read.DisposedSignal.GuardedAsync("the open read to be disposed");
            held.Read.DisposeCalls.Should().Be(1, "the open read was released once");
            feeds.State.Held.Should().Be(0);
            feeds.State.Unsubscriptions.Should().Be(1, "the feed subscription was released once");
            PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse("the refresh context was removed with the instance");
            Authenticates(held).Should().BeFalse("the proxy refuses the old credential");
            held.Put.Token.IsCancellationRequested.Should().BeTrue("the open upload was aborted");
            storage.Peek(UploadKey).Should().BeNull("the aborted upload stored nothing");
            backend.Container.ErrorsOf<PooledBindings>().Should().BeEmpty("no cleanup threw");
            var peerLease = acquired!;
            acquired = null;
            await peerLease.DisposeAsync().AsTask().GuardedAsync("replica b to release the lease");
            await cluster.Observed.WhenReleasedAsync(held.LeaseKey, 2);
            var events = cluster.Observed.Events.Where(slot => slot.Key == held.LeaseKey).ToList();
            var releases = events.Where(slot => slot.Kind == "release").ToList();
            releases[0].Outcome.Should().Be("True", "the instance's release removed its holder");
            releases.Should().HaveCount(2, "the instance's release and the peer's own release, nothing else");
            releases[0].Sequence.Should().BeLessThan(events.Last(slot => slot.Kind == "acquire").Sequence, "the instance's release happened before the peer took the lease");
        }
        finally
        {
            if (acquired is not null)
            {
                await acquired.DisposeAsync().AsTask().GuardedAsync("replica b to release the lease");
            }
        }
    }

    private bool Authenticates(HeldInstance held) =>
        backend.Container.Grants.Authenticate(PoolEgressListener.Loopback, Encoding.UTF8.GetBytes(held.Egress.Username), Encoding.UTF8.GetBytes(held.Egress.Password)) is not null;

    private sealed record HeldInstance(
        PooledPlugin Plugin,
        PoolReplica Replica,
        PooledBinding Binding,
        ProbeFile Probe,
        string LeaseKey,
        PoolEgressSettings Egress,
        InMemoryObjectStorage.PutRecord Put,
        InMemoryObjectStorage.ThrottledStream Read);
}

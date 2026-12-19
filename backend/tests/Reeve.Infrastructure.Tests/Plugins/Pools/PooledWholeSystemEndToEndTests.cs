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
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledWholeSystemRig : IAsyncLifetime
{
    private const string FixtureAssembly = "PluginForPool";
    private const string FixtureTypeId = "pool-fixture";
    private const string ReadKey = "whole/read.bin";
    private const string UploadKey = "whole/upload.bin";
    private const string GrantedHost = "held.test";

    private static readonly TimeSpan Guard = PooledCluster.Guard;
    private static readonly OAuthRefreshContext RefreshContext = new("https://provider.example/token", "fixture-client", "fixture-secret");

    private protected readonly PooledCluster cluster = new();
    private readonly InMemoryObjectStorage storage = new();
    private readonly RecordingBlockedEgress blocked = new();
    private readonly List<string> gates = [];
    private readonly TaskCompletionSource releaseTarget = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim connections = new(0);
    private protected readonly Guid instanceId = Guid.NewGuid();
    private LoopbackTarget target = null!;
    private protected PooledReplica backend = null!;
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
            await target.DisposeAsync();
            connections.Dispose();
        }
    }

    private protected static Task EndOf(HeldInstance held)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held.Binding.Ended.Register(() => ended.TrySetResult());
        return ended.Task;
    }

    private protected async Task<HeldInstance> StartHoldingAsync()
    {
        var replica = await backend.ReplicaAsync();
        var probe = backend.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, $"upload-{Guid.NewGuid():N}.gate");
        gates.Add(gate);
        var fakes = PoolHostFakes.Create();
        fakes.Host.Has<IPluginConnectionOwnership>().Returns(true);
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        fakes.Host.Has<IObjectStorageAccess>().Returns(true);
        fakes.Host.TryGet<IObjectStorageAccess>().Returns(access);
        var egressGate = new PluginEgressGate(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens([GrantedHost])), LanOnlyThroughOwnerAddresses: false),
            FixtureTypeId, instanceId, instanceId, backend.Logs.CreateLogger("gate"), new OpenEgressAlerts(), blocked, 1024 * 1024);
        fakes.Host.TryGet<PluginEgressGate>().Returns(egressGate);
        fakes.Host.Has<IHttpEgress>().Returns(true);
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["facade"] = "oauth.register,storage.open,storage.hold-upload,egress.hold",
            ["facade-arg"] = JsonSerializer.Serialize(new { instanceId, context = RefreshContext }, JsonSerializerOptions.Web),
            ["storage"] = ReadKey,
            ["upload-key"] = UploadKey,
            ["upload-gate"] = gate,
            ["http"] = $"http://{GrantedHost}:{target.Port}/",
        };
        var puts = storage.Puts.Count;
        var opened = storage.OpenedStreams.Count;

        var plugin = await backend.StartPluginAsync(factory, instanceId, config, fakes.Host);

        await probe.WaitForAsync("upload-held", "the plugin to hold an open upload");
        await connections.WaitAsync().GuardedAsync("the pinned connection to reach its target");
        var binding = backend.Bindings.FindInstance(instanceId, replica.ReplicaId)
            ?? throw new InvalidOperationException("The started instance is not bound to the pool replica.");
        var settings = backend.Container.Creates.Created.Last(request => request.InstanceId == instanceId).Grant.Egress
            ?? throw new InvalidOperationException("The instance was created without egress settings.");
        return new HeldInstance(
            plugin, replica, binding, probe, settings, storage.Puts[puts], storage.OpenedStreams[opened]);
    }

    private protected async Task AssertHeldAsync(HeldInstance held)
    {
        backend.Container.Handles.Count<object>(held.Binding).Should().Be(2, "the open read and the open upload");
        held.Read.Disposed.Should().BeFalse();
        (await PooledContextReads.ReadAsync(instanceId, held.Plugin)).Should().Be(RefreshContext, "the instance registered its refresh context in its pool");
        Authenticates(held).Should().BeTrue("the running instance's credential is accepted");
        backend.Container.Proxy.OpenConnections.Should().Be(1);
        held.Put.Ended.IsCompleted.Should().BeFalse();
    }

    private protected async Task AssertReleasedAsync(HeldInstance held)
    {
        await held.Put.Ended.GuardedAsync("the open upload to end");
        await backend.Container.Proxy.WhenIdleAsync().GuardedAsync("the proxy to close the pinned connection");
        backend.Container.Handles.Count<object>(held.Binding).Should().Be(0);
        await held.Read.DisposedSignal.GuardedAsync("the open read to be disposed");
        held.Read.DisposeCalls.Should().Be(1, "the open read was released once");
        (await PooledContextReads.ReadAsync(instanceId, held.Plugin)).Should().BeNull("the refresh context went with the instance");
        Authenticates(held).Should().BeFalse("the proxy refuses the old credential");
        held.Put.Token.IsCancellationRequested.Should().BeTrue("the open upload was aborted");
        storage.Peek(UploadKey).Should().BeNull("the aborted upload stored nothing");
        backend.Container.ErrorsOf<PooledBindings>().Should().BeEmpty("no cleanup threw");
    }

    private bool Authenticates(HeldInstance held) =>
        backend.Container.Grants.Authenticate(Encoding.UTF8.GetBytes(held.Egress.Username), Encoding.UTF8.GetBytes(held.Egress.Password)) is not null;

    private protected sealed record HeldInstance(
        PooledPlugin Plugin,
        PoolReplica Replica,
        PooledBinding Binding,
        ProbeFile Probe,
        PoolEgressSettings Egress,
        InMemoryObjectStorage.PutRecord Put,
        InMemoryObjectStorage.ThrottledStream Read);
}

public sealed class PooledWholeSystemEndToEndTests : PooledWholeSystemRig
{
    [Fact]
    public async Task Disposing_the_instance_releases_everything_it_held()
    {
        var held = await StartHoldingAsync();
        await AssertHeldAsync(held);

        await backend.EndPluginAsync(instanceId, held.Plugin);

        await AssertReleasedAsync(held);
    }

    [Fact]
    public async Task Losing_the_pool_releases_everything_when_the_grace_has_passed()
    {
        var held = await StartHoldingAsync();
        var restarted = EndOf(held);
        await AssertHeldAsync(held);

        await backend.Container.LosePoolAsync();

        restarted.IsCompleted.Should().BeFalse("the bindings stay until the grace has passed");
        backend.Container.Handles.Count<object>(held.Binding).Should().Be(2, "the handles are released with the replica, at the end of the grace");

        var next = await backend.Container.PoolReturnsAsync(async () =>
        {
            await restarted.GuardedAsync("the loss cleanup to end the bindings of the lost replica");
            await AssertReleasedAsync(held);
        });
        next.ReplicaId.Should().NotBe(held.Replica.ReplicaId);

        var again = await StartHoldingAsync();

        again.Replica.ReplicaId.Should().Be(next.ReplicaId);
        await AssertHeldAsync(again);
    }

    [Fact]
    public async Task Abandoning_a_connecting_replica_releases_everything_when_the_grace_has_passed()
    {
        var held = await StartHoldingAsync();
        var restarted = EndOf(held);
        await AssertHeldAsync(held);

        await backend.Container.AbandonPoolAsync();

        held.Replica.Lost.IsCancellationRequested.Should().BeFalse("Lost is raised only when the grace has passed");
        restarted.IsCompleted.Should().BeFalse("the bindings stay until the grace has passed");
        backend.Container.Handles.Count<object>(held.Binding).Should().Be(2, "the handles are released with the replica, at the end of the grace");
        held.Put.Ended.IsCompleted.Should().BeFalse("the open upload ends with the replica, at the end of the grace");

        await backend.Container.PassGraceOfLostPoolAsync();

        await restarted.GuardedAsync("the loss cleanup to end the bindings of the lost replica");
        await AssertReleasedAsync(held);
    }
}

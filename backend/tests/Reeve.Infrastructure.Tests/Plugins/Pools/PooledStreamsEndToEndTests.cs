using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledStreamsEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string ObjectKey = "streams/object.bin";
    private const int PatternBytes = 1024 * 1024;

    private protected static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly InMemoryObjectStorage storage = new();
    private readonly List<ProbeFile> probes = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    private protected static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private protected static async Task<T> Guarded<T>(Task<T> waited, string waitedFor)
    {
        try
        {
            return await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(index => (byte)((index * 31) + 7)).ToArray();

    private void StorageIsGranted()
    {
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.Host.TryGet<IObjectStorageAccess>().Returns(access);
        host.Host.Has<IObjectStorageAccess>().Returns(true);
    }

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected async Task<(IInputPlugin Input, PooledBinding Binding)> StartAsync(ProbeFile probe)
    {
        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        var binding = container.Bindings.FindInstance(_instanceId, replica.ReplicaId)
            ?? throw new InvalidOperationException("The started instance is not bound to the pool replica.");
        var input = manager.GetInputPlugin(_instanceId)
            ?? throw new InvalidOperationException("The started instance exposes no input plugin.");
        return (input, binding);
    }

    [Fact]
    public async Task A_pooled_plugin_stores_and_reads_back_an_object_larger_than_a_frame()
    {
        StorageIsGranted();
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.store"));
        _ = await StartAsync(probe);
        var expected = Convert.ToHexString(SHA256.HashData(Pattern(PatternBytes)));

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, $"\"{expected}\""));
        storage.Peek(ObjectKey).Should().NotBeNull();
        Convert.ToHexString(SHA256.HashData(storage.Peek(ObjectKey)!)).Should().Be(expected);
        storage.Peek(ObjectKey)!.Length.Should().Be(PatternBytes);
    }

    [Fact]
    public async Task A_pooled_plugin_without_storage_has_no_storage_facade()
    {
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.store"));
        var (_, binding) = await StartAsync(probe);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, "\"no-storage\""));
        storage.Keys.Should().BeEmpty();
        container.Handles.Count<IAsyncDisposable>(binding).Should().Be(0);
    }

    [Fact]
    public async Task Open_streams_end_when_the_instance_is_disposed()
    {
        StorageIsGranted();
        storage.Seed(ObjectKey, Pattern(3 * StorageWireLimits.ChunkBytes));
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.open"));
        var (_, binding) = await StartAsync(probe);
        var stream = storage.OpenedStreams.Single();
        var heldOpen = (container.Handles.Count<IAsyncDisposable>(binding), stream.Disposed);

        var stopped = await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await stream.DisposedSignal.WaitAsync(HangGuard);

        stopped.Should().BeOfType<CallResult.Stopped>();
        heldOpen.Should().Be((1, false));
        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, "\"opened\""));
        container.Handles.Count<IAsyncDisposable>(binding).Should().Be(0);
        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task The_stream_plugin_started_through_the_manager_runs_in_the_connecting_process()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));

        _ = await StartAsync(probe);

        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        replica.PoolId.Should().Be(PoolIds.Default);
        replica.ProcessId.Should().Be(container.ConnectedProcess!.ProcessId);
    }
}

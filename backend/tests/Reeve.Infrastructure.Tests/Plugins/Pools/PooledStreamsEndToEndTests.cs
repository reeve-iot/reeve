using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledStreamsEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string Source = "fixture-1";
    private const string ObjectKey = "streams/object.bin";
    private const int PatternBytes = 1024 * 1024;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledHandles handles = new(TimeProvider.System, NullLogger<PooledHandles>.Instance);
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly InMemoryObjectStorage storage = new();
    private readonly List<ProbeFile> probes = [];
    private PooledInstances instances = null!;
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        instances = new PooledInstances([handles], NullLogger<PooledInstances>.Instance);
        var endpoints = new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance);
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [new BaselineHostEndpoints(endpoints), new StorageHostEndpoints(endpoints, handles)],
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            supervisor,
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }));
        manager = NewManager(pooledTypes: types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await supervisor.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor.Dispose();
            await handles.DisposeAsync();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    private static async Task Guarded(Task waited, string waitedFor)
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

    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(index => (byte)((index * 31) + 7)).ToArray();

    private void StorageIsGranted()
    {
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.Host.TryGet<IObjectStorageAccess>().Returns(access);
        host.Host.Has<IObjectStorageAccess>().Returns(true);
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private async Task<(IInputPlugin Input, PooledBinding Binding)> StartAsync(ProbeFile probe)
    {
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        var binding = instances.Find(_instanceId, replica.ReplicaId)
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
        SetConfig(("storage", ObjectKey), ("probe", probe.Path));
        var (input, _) = await StartAsync(probe);
        var expected = Convert.ToHexString(SHA256.HashData(Pattern(PatternBytes)));

        await input.SendDeviceCommandAsync(Source, "store", "{}", CancellationToken.None).WaitAsync(HangGuard);

        probe.Lines().Should().Contain(expected);
        storage.Peek(ObjectKey).Should().NotBeNull();
        Convert.ToHexString(SHA256.HashData(storage.Peek(ObjectKey)!)).Should().Be(expected);
        storage.Peek(ObjectKey)!.Length.Should().Be(PatternBytes);
    }

    [Fact]
    public async Task A_pooled_plugin_without_storage_has_no_storage_facade()
    {
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path));
        var (input, binding) = await StartAsync(probe);

        await input.SendDeviceCommandAsync(Source, "store", "{}", CancellationToken.None).WaitAsync(HangGuard);

        probe.Lines().Should().Contain("no-storage");
        storage.Keys.Should().BeEmpty();
        handles.Count<IAsyncDisposable>(binding).Should().Be(0);
    }

    [Fact]
    public async Task Open_streams_end_when_the_instance_is_disposed()
    {
        StorageIsGranted();
        storage.Seed(ObjectKey, Pattern(3 * StorageWireLimits.ChunkBytes));
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path));
        var (input, binding) = await StartAsync(probe);
        await input.SendDeviceCommandAsync(Source, "open", "{}", CancellationToken.None).WaitAsync(HangGuard);
        var stream = storage.OpenedStreams.Single();
        var heldOpen = (handles.Count<IAsyncDisposable>(binding), stream.Disposed);

        var stopped = await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await stream.DisposedSignal.WaitAsync(HangGuard);

        stopped.Should().BeOfType<CallResult.Stopped>();
        heldOpen.Should().Be((1, false));
        probe.Lines().Should().Contain("opened");
        handles.Count<IAsyncDisposable>(binding).Should().Be(0);
        stream.Disposed.Should().BeTrue();
    }
}

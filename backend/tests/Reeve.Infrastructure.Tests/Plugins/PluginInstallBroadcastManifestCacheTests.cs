using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallBroadcastManifestCacheTests : IDisposable
{
    private const string ThisReplica = "replica-a";
    private const string PeerReplica = "replica-b";
    private const string PluginTypeId = "acme.zwave";

    private readonly string root = Path.Combine(
        Path.GetTempPath(), "reeve-broadcast-cache-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> reads = [];
    private readonly AdvanceableClock clock = new(DateTimeOffset.UnixEpoch);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task A_peer_install_makes_the_next_scan_read_the_roots_again()
    {
        var cache = WarmCache();
        var records = new FakePluginInstallationRecords();
        records.Add(PluginTypeId, "1.0.0");

        await Broadcaster(cache, records).ApplyInstallAsync(
            new PluginInstallEvent(
                Guid.NewGuid().ToString("D"), PluginTypeId, "1.0.0", "Native", PeerReplica),
            CancellationToken.None);

        cache.ScanInstallRoot(root);

        reads.Should().ContainSingle("a peer's install is exactly what the cached parse may no longer describe");
    }

    [Fact]
    public async Task A_replicas_own_install_message_does_not_drop_its_cache()
    {
        var cache = WarmCache();
        var records = new FakePluginInstallationRecords();

        await Broadcaster(cache, records).ProcessMessageAsync(
            new PluginInstallEvent(
                Guid.NewGuid().ToString("D"), PluginTypeId, "1.0.0", "Native", ThisReplica),
            CancellationToken.None);

        cache.ScanInstallRoot(root);

        reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_declined_peer_install_does_not_drop_the_cache()
    {
        var cache = WarmCache();
        var records = new FakePluginInstallationRecords();

        await Broadcaster(cache, records).ApplyInstallAsync(
            new PluginInstallEvent(
                Guid.NewGuid().ToString("D"), PluginTypeId, "1.0.0", "Native", PeerReplica),
            CancellationToken.None);

        cache.ScanInstallRoot(root);

        records.Reads.Should().Be(1, "the decline is the readable-but-empty table's, not a failed read's");
        reads.Should().BeEmpty("the receiver declined the event and touched nothing");
    }

    private InstalledPluginManifestCache WarmCache()
    {
        var directory = Path.Combine(root, PluginTypeId + "-1.0.0");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, InstalledPluginManifest.FileName);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            pluginTypeId = PluginTypeId,
            dllAssetName = "Acme.Zwave.dll",
            version = "1.0.0",
        }));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));

        var cache = new InstalledPluginManifestCache(
            dir =>
            {
                reads.Add(dir);
                return InstalledPluginManifest.TryRead(dir);
            },
            clock);

        cache.ScanInstallRoot(root).Should().ContainSingle();
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.ScanInstallRoot(root).Should().ContainSingle();
        reads.Clear();
        return cache;
    }

    private static PluginInstallBroadcaster Broadcaster(
        InstalledPluginManifestCache cache, FakePluginInstallationRecords records)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(ThisReplica);

        var lockProvider = Substitute.For<IClusterMutexProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));

        var services = new ServiceCollection();
        services.AddSingleton<IPluginInstallationRecords>(records);

        return new PluginInstallBroadcaster(
            replicaIdentity: identity,
            lockProvider: lockProvider,
            activator: Substitute.For<IPluginInstallActivator>(),
            logger: NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            scopeFactory: services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            manifestCache: cache,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }
}

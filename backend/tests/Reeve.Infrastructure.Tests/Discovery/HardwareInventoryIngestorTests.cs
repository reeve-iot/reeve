using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Discovery;
using Reeve.Discovery.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class HardwareInventoryIngestorTests
{
    private sealed class InMemoryStore : INodeHardwareInventoryStore
    {
        private readonly List<NodeHardwareInventoryItem> _items = new();

        public IReadOnlyList<NodeHardwareInventoryItem> Items => _items;

        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult(_items.FirstOrDefault(i => i.NodeName == nodeName && i.DevicePath == devicePath));

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct)
        {
            _items.Add(item);
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
                _items.Where(i => i.NodeName == nodeName).OrderBy(i => i.DevicePath).ToList());

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(_items.ToList());
    }

    private sealed class TtlHonoringStore : INodeHardwareInventoryStore
    {
        private readonly List<NodeHardwareInventoryItem> _items = new();
        private readonly MutableClock _clock;
        private readonly TimeSpan _freshnessWindow;

        public TtlHonoringStore(MutableClock clock, int inventoryTtlMinutes)
        {
            _clock = clock;
            _freshnessWindow = TimeSpan.FromMinutes(Math.Max(1, inventoryTtlMinutes));
        }

        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult(_items.FirstOrDefault(i => i.NodeName == nodeName && i.DevicePath == devicePath));

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct)
        {
            _items.Add(item);
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct)
        {
            var cutoff = _clock.UtcNow - _freshnessWindow;
            return Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
                _items.Where(i => i.NodeName == nodeName && i.LastSeenUtc >= cutoff)
                    .OrderBy(i => i.DevicePath).ToList());
        }

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct)
        {
            var cutoff = _clock.UtcNow - _freshnessWindow;
            return Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
                _items.Where(i => i.LastSeenUtc >= cutoff).ToList());
        }
    }

    private const string PathA = "/dev/serial/by-id/usb-adapter-A";
    private const string PathB = "/dev/serial/by-id/usb-adapter-B";
    private static readonly DateTimeOffset T0 = new(2026, 7, 14, 10, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock(DateTimeOffset now) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static HardwareInventoryEnvelope Env(string node, string path, DateTimeOffset observed, string? label = "L") =>
        new(NodeName: node, DeviceKind: "usb-serial", DevicePath: path, Label: label,
            Attributes: new Dictionary<string, object?> { ["vendor"] = "10c4" }, ObservedAtUtc: observed);

    [Fact]
    public async Task Ingest_creates_a_node_attributed_item()
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);

        store.Items.Should().ContainSingle();
        var item = store.Items.Single();
        item.NodeName.Should().Be("node-1");
        item.DevicePath.Should().Be(PathA);
        item.FirstSeenUtc.Should().Be(T0);
        item.LastSeenUtc.Should().Be(T0);
    }

    [Fact]
    public async Task Ingest_stamps_freshness_from_the_backend_clock_not_the_publishers_skewed_timestamp()
    {
        var store = new InMemoryStore();
        var backendNow = T0;
        var sut = new HardwareInventoryIngestor(store, new MutableClock(backendNow));

        await sut.IngestAsync(Env("node-1", PathA, backendNow.AddHours(2)), CancellationToken.None);

        var item = store.Items.Single();
        item.LastSeenUtc.Should().Be(backendNow, "freshness is stamped from the backend clock, not the skewed publisher time");
        item.FirstSeenUtc.Should().Be(backendNow, "first-seen is likewise the backend ingest time");
    }

    [Fact]
    public async Task Two_nodes_same_path_do_not_collide()
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);
        await sut.IngestAsync(Env("node-2", PathA, T0), CancellationToken.None);

        store.Items.Should().HaveCount(2);
        store.Items.Select(i => i.NodeName).Should().BeEquivalentTo(new[] { "node-1", "node-2" });
    }

    [Fact]
    public async Task Republish_is_idempotent_and_advances_last_seen()
    {
        var store = new InMemoryStore();
        var clock = new MutableClock(T0);
        var sut = new HardwareInventoryIngestor(store, clock);

        await sut.IngestAsync(Env("node-1", PathA, T0, label: "first"), CancellationToken.None);
        clock.UtcNow = T0.AddMinutes(10);
        await sut.IngestAsync(Env("node-1", PathA, T0.AddMinutes(10), label: "second"), CancellationToken.None);

        store.Items.Should().ContainSingle("re-observing the same (node, path) must not duplicate");
        var item = store.Items.Single();
        item.FirstSeenUtc.Should().Be(T0);
        item.LastSeenUtc.Should().Be(T0.AddMinutes(10), "the re-sighting advances LastSeenUtc to the backend clock");
        item.Label.Should().Be("second");
    }

    [Fact]
    public async Task Republish_never_regresses_last_seen_backward()
    {
        var store = new InMemoryStore();
        var clock = new MutableClock(T0.AddMinutes(30));
        var sut = new HardwareInventoryIngestor(store, clock);

        await sut.IngestAsync(Env("node-1", PathA, T0, label: "recent"), CancellationToken.None);
        clock.UtcNow = T0;
        await sut.IngestAsync(Env("node-1", PathA, T0, label: "older"), CancellationToken.None);

        store.Items.Single().LastSeenUtc.Should().Be(
            T0.AddMinutes(30), "a backward stamp must not regress the freshest LastSeenUtc");
    }

    [Fact]
    public async Task GetForNode_returns_the_nodes_device_paths()
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));
        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);
        await sut.IngestAsync(Env("node-1", PathB, T0), CancellationToken.None);
        await sut.IngestAsync(Env("node-2", PathA, T0), CancellationToken.None);

        var forNode1 = await store.GetForNodeAsync("node-1", CancellationToken.None);

        forNode1.Select(i => i.DevicePath).Should().BeEquivalentTo(new[] { PathA, PathB });
    }

    [Fact]
    public async Task Unknown_node_yields_empty()
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));
        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);

        var forUnknown = await store.GetForNodeAsync("no-such-node", CancellationToken.None);

        forUnknown.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", PathA)]
    [InlineData("   ", PathA)]
    [InlineData("node-1", "")]
    public async Task Envelope_without_node_or_path_is_dropped(string node, string path)
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.IngestAsync(Env(node, path, T0), CancellationToken.None);

        store.Items.Should().BeEmpty();
    }

    [Theory]
    [InlineData("totally-bogus")]
    [InlineData("dev/serial/by-id/usb-x")]
    [InlineData("/etc/passwd")]
    [InlineData("../../dev/ttyUSB0")]
    [InlineData("rm -rf /")]
    [InlineData("/devil/ttyUSB0")]
    public async Task Non_dev_device_path_is_rejected(string path)
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.IngestAsync(Env("node-1", path, T0), CancellationToken.None);

        store.Items.Should().BeEmpty("only absolute /dev/ paths are trusted at ingest");
    }

    [Fact]
    public async Task Dev_device_path_is_accepted()
    {
        var store = new InMemoryStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.IngestAsync(Env("node-1", "/dev/ttyUSB0", T0), CancellationToken.None);

        store.Items.Should().ContainSingle();
    }

    private sealed class UniqueViolationOnInsertStore : INodeHardwareInventoryStore
    {
        private readonly List<NodeHardwareInventoryItem> _committed = new();
        public int SaveAttempts { get; private set; }
        public IReadOnlyList<NodeHardwareInventoryItem> Committed => _committed;

        public UniqueViolationOnInsertStore(NodeHardwareInventoryItem peerRow) => _committed.Add(peerRow);

        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult<NodeHardwareInventoryItem?>(null);

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task SaveChangesAsync(CancellationToken ct)
        {
            SaveAttempts++;
            throw new DbUpdateException(
                "duplicate key value violates unique constraint",
                new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        }

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
                _committed.Where(i => i.NodeName == nodeName).ToList());

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(_committed.ToList());
    }

    private sealed class GenericFailureStore : INodeHardwareInventoryStore
    {
        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult<NodeHardwareInventoryItem?>(null);

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task SaveChangesAsync(CancellationToken ct) =>
            throw new DbUpdateException(
                "value too long for type",
                new PostgresException("bad", "ERROR", "ERROR", PostgresErrorCodes.StringDataRightTruncation));

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(Array.Empty<NodeHardwareInventoryItem>());

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(Array.Empty<NodeHardwareInventoryItem>());
    }

    [Fact]
    public async Task Unique_violation_on_first_insert_converges_and_does_not_throw()
    {
        var peerRow = new NodeHardwareInventoryItem(
            id: Guid.NewGuid(), nodeName: "node-1", deviceKind: "usb-serial", devicePath: PathA,
            label: "peer", attributesJson: null, firstSeenUtc: T0, lastSeenUtc: T0);
        var store = new UniqueViolationOnInsertStore(peerRow);
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.Invoking(x => x.IngestAsync(Env("node-1", PathA, T0.AddMinutes(1)), CancellationToken.None))
            .Should().NotThrowAsync("a unique-constraint race is a peer converge, not a rejection");

        store.Committed.Should().ContainSingle("exactly one row survives the race");
        store.SaveAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Non_unique_db_update_exception_still_propagates()
    {
        var store = new GenericFailureStore();
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0));

        await sut.Invoking(x => x.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();
    }

    private sealed class ConcurrencyOnUpdateStore : INodeHardwareInventoryStore
    {
        private readonly NodeHardwareInventoryItem _existing;
        public int SaveAttempts { get; private set; }

        public ConcurrencyOnUpdateStore(NodeHardwareInventoryItem existing) => _existing = existing;

        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult<NodeHardwareInventoryItem?>(_existing);

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct) => Task.CompletedTask;

        public Task SaveChangesAsync(CancellationToken ct)
        {
            SaveAttempts++;
            throw new DbUpdateConcurrencyException("row vanished (swept) between Find and SaveChanges");
        }

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(Array.Empty<NodeHardwareInventoryItem>());

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(Array.Empty<NodeHardwareInventoryItem>());
    }

    [Fact]
    public async Task Concurrency_exception_on_update_converges_and_is_not_a_rejection()
    {
        var existing = new NodeHardwareInventoryItem(
            id: Guid.NewGuid(), nodeName: "node-1", deviceKind: "usb-serial", devicePath: PathA,
            label: "old", attributesJson: null, firstSeenUtc: T0, lastSeenUtc: T0);
        var store = new ConcurrencyOnUpdateStore(existing);
        var sut = new HardwareInventoryIngestor(store, new MutableClock(T0.AddMinutes(5)));

        await sut.Invoking(x => x.IngestAsync(Env("node-1", PathA, T0.AddMinutes(5)), CancellationToken.None))
            .Should().NotThrowAsync("a sweep-vs-update race is a converge, not a rejection");

        store.SaveAttempts.Should().Be(1);
    }

    private const int OnDemandInventoryTtlMinutes = 10080;

    [Fact]
    public void Inventory_ttl_default_is_retuned_for_the_on_demand_cadence()
    {
        new DiscoveryOptions().InventoryTtlMinutes.Should().Be(
            OnDemandInventoryTtlMinutes, "the default is retuned for the manual/on-demand scan cadence");
        new DiscoveryOptions().InventoryTtlMinutes.Should().BeGreaterThan(
            60, "the on-demand window must comfortably exceed a 60-minute continuous-publish window");

        var opts = new DiscoveryOptions();
        opts.IntervalSeconds.Should().Be(300);
        opts.CandidateTtlMinutes.Should().Be(60);
        opts.MaxCandidates.Should().Be(1000);
    }

    [Fact]
    public async Task Retuned_window_still_offers_a_device_scanned_past_the_old_60min_ttl()
    {
        var clock = new MutableClock(T0);
        var store = new TtlHonoringStore(clock, new DiscoveryOptions().InventoryTtlMinutes);
        var sut = new HardwareInventoryIngestor(store, clock);

        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);
        clock.UtcNow = T0.AddMinutes(90);

        var offered = await store.GetForNodeAsync("node-1", CancellationToken.None);

        offered.Select(i => i.DevicePath).Should().ContainSingle().Which.Should().Be(
            PathA, "under the retuned on-demand window a device from the latest scan is still offered at 90 min");
    }

    [Fact]
    public async Task Continuous_publish_install_that_pins_ttl_to_60_still_ages_out_at_60min()
    {
        var clock = new MutableClock(T0);
        var store = new TtlHonoringStore(clock, inventoryTtlMinutes: 60);
        var sut = new HardwareInventoryIngestor(store, clock);

        await sut.IngestAsync(Env("node-1", PathA, T0), CancellationToken.None);
        clock.UtcNow = T0.AddMinutes(90);

        var offered = await store.GetForNodeAsync("node-1", CancellationToken.None);

        offered.Should().BeEmpty("with a 60-min window a 90-min-old device ages out");
    }
}

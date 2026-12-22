using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class DeviceStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_every_device_with_its_sources_from_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_every_device_with_its_sources_from_the_snapshot)}-{Guid.NewGuid():N}");
        var merged = AddDevice(db, "Hallway", "Light", ("a-1", 0), ("a-2", 1));
        var retired = AddRetiredDevice(db);
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await DeviceStateLoader.LoadAsync(read, null, CancellationToken.None);

        var createdIds = new[] { merged.Id, retired.Id };
        var createdRows = rows.Where(row => createdIds.Contains(row.Id)).ToList();
        createdRows.Select(row => row.Id).Should().BeEquivalentTo(createdIds);
        var hallway = createdRows.Single(row => row.Id == merged.Id);
        hallway.FriendlyName.Should().Be("Hallway");
        hallway.DeviceType.Should().Be("Light");
        hallway.RetiredAtUtc.Should().BeNull();
        hallway.Sources.Select(source => (source.ExternalId, source.Priority, source.DeviceType))
            .Should().BeEquivalentTo([("a-1", 0, "Light"), ("a-2", 1, "Light")]);
        createdRows.Single(row => row.Id == retired.Id).Sources.Should().BeEmpty("a retired device keeps its name and id but owns no source");
        createdRows.Single(row => row.Id == retired.Id).RetiredAtUtc.Should().NotBeNull("the gate must see the retirement, not only the absence of sources");
    }

    [Fact]
    public async Task Loads_what_an_ingest_view_is_built_from_in_a_fixed_order()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_what_an_ingest_view_is_built_from_in_a_fixed_order)}-{Guid.NewGuid():N}");
        var device = AddDevice(db, "Hallway", "Light", ("a-1", 0), ("a-2", 1), ("a-3", 2));
        device.SetFreshnessTtlSecondsOverride(30, Now);
        device.SetFailoverPolicy(FailoverPolicy.Sticky, Now);
        device.SetCriticalCapabilityKeys(["light.state"]);
        var others = Enumerable.Range(0, 5).Select(number => AddDevice(db, $"Other {number}", "Light", ($"o-{number}", 0)).Id).ToList();
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await DeviceStateLoader.LoadAsync(read, null, CancellationToken.None);

        var hallway = rows.Single(row => row.Id == device.Id);
        hallway.FreshnessTtlSecondsOverride.Should().Be(30);
        hallway.FailoverPolicy.Should().Be(FailoverPolicy.Sticky);
        hallway.CriticalCapabilityKeysJson.Should().Be(device.CriticalCapabilityKeysJson);
        hallway.Sources.Select(source => source.Id).Should().Equal(
            device.Sources.Select(source => source.Id).OrderBy(id => id.ToString("N"), StringComparer.Ordinal));
        rows.Select(row => row.Id).Should().Contain(others)
            .And.BeInAscendingOrder(Comparer<Guid>.Create((left, right) => string.CompareOrdinal(left.ToString("N"), right.ToString("N"))));
    }

    [Fact]
    public async Task Loads_only_the_hinted_devices()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_only_the_hinted_devices)}-{Guid.NewGuid():N}");
        var first = AddDevice(db, "First", "Light", ("f-1", 0));
        AddDevice(db, "Second", "Light", ("s-1", 0));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await DeviceStateLoader.LoadAsync(read, new HashSet<Guid> { first.Id, Guid.NewGuid() }, CancellationToken.None);

        rows.Select(row => row.Id).Should().BeEquivalentTo([first.Id]);
    }

    [Fact]
    public async Task Does_not_see_a_device_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_a_device_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var before = AddDevice(db, "Before", "Light", ("b-1", 0));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        (await DeviceStateLoader.LoadAsync(read, null, CancellationToken.None))
            .Select(row => row.Id).Should().Contain(before.Id);

        AddDevice(db, "After", "Light", ("a-1", 0));
        await db.SaveChangesAsync();

        var rows = await DeviceStateLoader.LoadAsync(read, null, CancellationToken.None);
        rows.Select(row => row.Id).Should().BeEquivalentTo([before.Id], "the pass's snapshot predates the second device");
    }

    [Fact]
    public async Task Two_instances_with_one_external_id_load_as_two_sources()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Two_instances_with_one_external_id_load_as_two_sources)}-{Guid.NewGuid():N}");
        var first = AddDevice(db, "First", "Light", ("shared", 0));
        var second = AddDevice(db, "Second", "Light", ("shared", 0));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await DeviceStateLoader.LoadAsync(read, null, CancellationToken.None);
        var state = DeviceState.Load(rows);

        var createdIds = new[] { first.Id, second.Id };
        var createdRows = rows.Where(row => createdIds.Contains(row.Id)).ToList();
        createdRows.Select(row => row.Id).Should().BeEquivalentTo(createdIds);
        var sources = createdRows.SelectMany(row => row.Sources).ToList();
        sources.Should().HaveCount(2);
        sources.Select(source => source.PluginInstanceId).Distinct().Should().HaveCount(2);
        state.DeviceIds.Should().Contain(first.Id);
        state.DeviceIds.Should().Contain(second.Id);
    }

    private static LogicalDevice AddDevice(ReeveDbContext db, string name, string type, params (string ExternalId, int Priority)[] sources)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var primary = new DeviceSource(pluginId, sources[0].ExternalId, type, "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), type, name, null, primary, Now);
        foreach (var (externalId, _) in sources.Skip(1))
        {
            device.AttachSource(new DeviceSource(pluginId, externalId, type, "test", Now), Now);
        }
        db.LogicalDevices.Add(device);
        return device;
    }

    private static LogicalDevice AddRetiredDevice(ReeveDbContext db)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, Guid.NewGuid().ToString("N"), "Light", "test", Now);
        var original = new LogicalDevice(Guid.NewGuid(), "Light", "Old light", null, source, Now);
        var result = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), Now);
        db.LogicalDevices.AddRange(result.From, result.Target);
        return result.From;
    }

    private sealed class SnapshotPass : IAsyncDisposable
    {
        private readonly NpgsqlConnection connection;
        private readonly NpgsqlTransaction transaction;
        private readonly ServiceProvider services = ReconcileTestServices.Create();

        private SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            this.connection = connection;
            this.transaction = transaction;
            Context = new ReconcileContext(
                DeviceReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        }

        public ReconcileContext Context { get; }

        public static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
        {
            var connection = new NpgsqlConnection(source.Database.GetConnectionString());
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }

            return new SnapshotPass(connection, transaction);
        }

        public ReeveDbContext CreateReadContext() =>
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services).Create(Context);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}

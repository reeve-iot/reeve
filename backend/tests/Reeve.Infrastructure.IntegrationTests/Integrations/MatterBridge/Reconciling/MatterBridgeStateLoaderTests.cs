using System.Data;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Integrations.MatterBridge.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class MatterBridgeStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_the_options_the_exposed_devices_and_the_exported_scenes_from_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_the_options_the_exposed_devices_and_the_exported_scenes_from_the_snapshot)}-{Guid.NewGuid():N}");
        var user = Guid.NewGuid();
        db.SeedUser(user);
        db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), MatterBridgeWellKnownIds.SettingsKey, "config", """{"enabled":true,"instanceId":"stored"}""", Now));
        var exposed = AddDevice(db, $$"""{"isExposed":true,"{{MatterBridgeWellKnownIds.ExportedNameKey}}":"Kitchen"}""");
        AddDevice(db, """{"isExposed":false}""");
        AddDevice(db, """{"other":1}""");
        var exported = AddScene(db, user, "Evening", isEnabled: false, isExposed: true);
        AddScene(db, user, "Morning", isEnabled: true, isExposed: false);
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Options.Should().NotBeNull();
        rows.Options!.Enabled.Should().BeTrue();
        rows.Options.InstanceId.Should().Be("stored");
        rows.Devices.Should().ContainSingle().Which.Should().Be(new MatterDeviceRow(exposed, new MatterDeviceExposure("Kitchen", null, null)));
        rows.Scenes.Should().ContainSingle().Which.Should().Be(new MatterSceneRow(exported, "Evening", false));
    }

    [Fact]
    public async Task Without_a_stored_options_row_the_options_are_absent()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Without_a_stored_options_row_the_options_are_absent)}-{Guid.NewGuid():N}");

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Options.Should().BeNull();
        rows.Devices.Should().BeEmpty();
        rows.Scenes.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_see_an_exposure_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_an_exposure_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var before = AddDevice(db, """{"isExposed":true}""");
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        (await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None))
            .Devices.Select(row => row.LogicalDeviceId).Should().BeEquivalentTo([before]);

        AddDevice(db, """{"isExposed":true}""");
        await db.SaveChangesAsync();

        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);
        rows.Devices.Select(row => row.LogicalDeviceId).Should().BeEquivalentTo([before], "the pass's snapshot predates the second exposure");
    }

    [Fact]
    public async Task A_pass_whose_hints_mix_scene_and_device_ids_loads_everything()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_pass_whose_hints_mix_scene_and_device_ids_loads_everything)}-{Guid.NewGuid():N}");
        var user = Guid.NewGuid();
        db.SeedUser(user);
        var device = AddDevice(db, """{"isExposed":true}""");
        var scene = AddScene(db, user, "Evening", isEnabled: true, isExposed: true);
        await db.SaveChangesAsync();
        var previous = MatterBridgeState.Build(new MatterBridgeRows(null, [], []));

        await using var pass = await SnapshotPass.BeginAsync(db);
        var context = new ReconcileContext(
            MatterBridgeReconciler.Type, 0, 1, 1, false, new HashSet<string> { scene.ToString(), device.ToString(), "", "not-an-id" }, previous,
            pass.Transaction, _ => throw new NotSupportedException());
        var reconciler = new MatterBridgeReconciler(
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), ReconcileTestServices.Create()),
            new MatterBridgeStateSignal());

        var state = (MatterBridgeState)(await reconciler.ReconcileAsync(context, CancellationToken.None)).State;

        state.ExposedDevices.Keys.Should().BeEquivalentTo([device]);
        state.ExportedScenes.Keys.Should().BeEquivalentTo([scene]);
    }

    private static Guid AddDevice(ReeveDbContext db, string metadataJson)
    {
        var plugin = Guid.NewGuid();
        db.SeedPluginInstance(plugin);
        var source = new DeviceSource(plugin, Guid.NewGuid().ToString("N"), "Light", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(device.Id, plugin, JsonDocument.Parse(metadataJson), Now));
        return device.Id;
    }

    private static Guid AddScene(ReeveDbContext db, Guid user, string name, bool isEnabled, bool isExposed)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, isEnabled, user, Now);
        db.Scenes.Add(scene);
        db.SceneBridgeExposures.Add(new SceneBridgeExposure(scene.Id, isExposed));
        return scene.Id;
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
                MatterBridgeReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        }

        public ReconcileContext Context { get; }

        public NpgsqlTransaction Transaction => transaction;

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

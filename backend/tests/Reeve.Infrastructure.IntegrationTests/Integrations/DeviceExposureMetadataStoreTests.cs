using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Integrations;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Integrations;

[Collection("InfrastructureIntegration")]
public sealed class DeviceExposureMetadataStoreTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);

    private sealed class World(ServiceProvider provider, Guid deviceId, Guid instanceId) : IAsyncDisposable
    {
        public Guid DeviceId { get; } = deviceId;

        public Guid InstanceId { get; } = instanceId;

        public ServiceProvider Services => provider;

        public InfrastructurePluginDeviceMetadata Plugin() =>
            new(InstanceId, PluginDeviceTypeScope.NoTypes, Ownership(), provider.GetRequiredService<IServiceScopeFactory>(), hostView: false);

        public InfrastructurePluginDeviceMetadata Bridge() =>
            new(MatterBridgeWellKnownIds.MatterBridge, PluginDeviceTypeScope.AllTypes, Ownership(), provider.GetRequiredService<IServiceScopeFactory>(), hostView: true);

        private PluginDeviceOwnershipIndex Ownership()
        {
            var owned = new FakeDeviceView();
            var index = owned.Index;
            owned.Own("ext-1", new OwnedDevice(InstanceId, DeviceId, "Light"));
            return index;
        }

        public async Task<T> WithStoreAsync<T>(Func<IDeviceExposureMetadataStore, Task<T>> action)
        {
            await using var scope = provider.CreateAsyncScope();
            return await action(scope.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>());
        }

        public async Task<JsonElement?> BlobAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.DeviceCloudExposures.AsNoTracking().SingleOrDefaultAsync(m => m.LogicalDeviceId == DeviceId);
            return row?.MetadataJson?.RootElement.Clone();
        }

        public async Task<DeviceCloudExposure?> RowAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.DeviceCloudExposures.AsNoTracking().SingleOrDefaultAsync(m => m.LogicalDeviceId == DeviceId);
        }

        public async Task<Guid> AddSecondSourceAsync(string externalId = "ext-2")
        {
            var otherInstance = Guid.NewGuid();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SeedPluginInstance(otherInstance);
            var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == DeviceId);
            var source = new DeviceSource(otherInstance, externalId, "Light", null, At);
            device.AttachSource(source, At);
            db.Entry(source).State = EntityState.Added;
            await db.SaveChangesAsync();
            return otherInstance;
        }

        public async Task ReleaseAsync(Guid pluginInstanceId)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await SqlDeviceExposureMetadataStore.ReleasePluginInstanceAsync(db, pluginInstanceId, At, CancellationToken.None);
            await transaction.CommitAsync();
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private static async Task<World> NewWorldAsync()
    {
        var database = $"exposure_meta_{Guid.NewGuid():N}";
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(database))
        {
            seed.SeedPluginInstance(instanceId);
            var source = new DeviceSource(instanceId, "ext-1", "Light", null, At);
            seed.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Lamp", null, source, At));
            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        var connection = TestDbContextFactory.ConnectionStringForTestDatabase(database);
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connection).UseTimescaleDb());
        services.AddSingleton<ISystemClock>(new TestClock(At));
        services.AddScoped<IDeviceExposureMetadataStore, SqlDeviceExposureMetadataStore>();
        return new World(services.BuildServiceProvider(), deviceId, instanceId);
    }

    private static JsonDocument Json(string json) => JsonDocument.Parse(json);

    private static void SameJson(JsonElement actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual.GetRawText()), JsonNode.Parse(expected)).Should().BeTrue();

    private static Task BridgeSetAsync(World w, string key, string? valueJson) =>
        w.WithStoreAsync(store => store.SetKeyAsync(w.DeviceId, w.InstanceId, key, valueJson, At, CancellationToken.None));

    [Fact]
    public async Task Plugin_write_keeps_the_bridge_flag_and_name_and_replaces_its_own_keys()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "isExposed", "true");
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");
        var plugin = w.Plugin();
        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall","stale":1}"""), CancellationToken.None);

        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"kitchen"}"""), CancellationToken.None);

        var blob = (await w.BlobAsync())!.Value;
        blob.GetProperty("isExposed").GetBoolean().Should().BeTrue();
        blob.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        blob.GetProperty("zone").GetString().Should().Be("kitchen");
        blob.TryGetProperty("stale", out _).Should().BeFalse("a plugin removes its own key by leaving it out of the next write");
    }

    [Fact]
    public async Task Plugin_write_cannot_set_or_drop_a_host_key_or_the_exposure_flag()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");
        await BridgeSetAsync(w, "isExposed", "true");
        var plugin = w.Plugin();

        await plugin.SetAsync(w.DeviceId, Json("""{"matterBridgeName":"Hijack","isExposed":false}"""), CancellationToken.None);

        var blob = (await w.BlobAsync())!.Value;
        blob.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        blob.GetProperty("isExposed").GetBoolean().Should().BeTrue("the exposure flag is the owner's, so a plugin write cannot change it");
    }

    [Fact]
    public async Task Null_plugin_write_clears_plugin_keys_and_keeps_host_keys()
    {
        await using var w = await NewWorldAsync();
        var plugin = w.Plugin();
        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");

        await plugin.SetAsync(w.DeviceId, null, CancellationToken.None);

        var blob = (await w.BlobAsync())!.Value;
        blob.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        blob.TryGetProperty("zone", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Bridge_write_keeps_the_plugin_keys_and_removes_only_the_named_key()
    {
        await using var w = await NewWorldAsync();
        await w.Plugin().SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");
        await BridgeSetAsync(w, "isExposed", "true");

        await BridgeSetAsync(w, "matterBridgeName", null);

        var blob = (await w.BlobAsync())!.Value;
        blob.GetProperty("zone").GetString().Should().Be("hall");
        blob.GetProperty("isExposed").GetBoolean().Should().BeTrue();
        blob.TryGetProperty("matterBridgeName", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Plugin_delete_removes_plugin_keys_but_keeps_the_bridge_flag_and_name()
    {
        await using var w = await NewWorldAsync();
        var plugin = w.Plugin();
        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        await BridgeSetAsync(w, "isExposed", "true");
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");

        await plugin.DeleteAsync(w.DeviceId, CancellationToken.None);

        var kept = (await w.BlobAsync())!.Value;
        kept.GetProperty("isExposed").GetBoolean().Should().BeTrue("exposure is the owner's choice, not the plugin's to withdraw");
        kept.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        kept.TryGetProperty("zone", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Plugin_delete_removes_a_row_that_holds_only_plugin_keys()
    {
        await using var w = await NewWorldAsync();
        var plugin = w.Plugin();
        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);

        await plugin.DeleteAsync(w.DeviceId, CancellationToken.None);

        (await w.BlobAsync()).Should().BeNull("nothing the host owns is left, so the row goes");
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("7")]
    public async Task A_plugin_document_that_is_not_an_object_round_trips_and_leaves_the_bridge_keys_alone(string json)
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "isExposed", "true");
        var plugin = w.Plugin();

        await plugin.SetAsync(w.DeviceId, Json(json), CancellationToken.None);

        using var read = await plugin.GetAsync(w.DeviceId, CancellationToken.None);
        SameJson(read!.RootElement, json);
        (await w.BlobAsync())!.Value.GetProperty("isExposed").GetBoolean().Should().BeTrue();

        await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        using var replaced = await plugin.GetAsync(w.DeviceId, CancellationToken.None);
        replaced!.RootElement.TryGetProperty("zone", out _).Should().BeTrue("an object replaces the earlier document");
        replaced.RootElement.TryGetProperty("$document", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Releasing_a_plugin_instance_keeps_host_keys_on_a_row_moved_to_a_surviving_source()
    {
        await using var w = await NewWorldAsync();
        var other = await w.AddSecondSourceAsync();
        await w.Plugin().SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        await BridgeSetAsync(w, "isExposed", "true");
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");

        await w.ReleaseAsync(w.InstanceId);

        var row = await w.RowAsync();
        row!.PluginInstanceId.Should().Be(other);
        var blob = row.MetadataJson!.RootElement;
        blob.GetProperty("isExposed").GetBoolean().Should().BeTrue();
        blob.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        blob.TryGetProperty("zone", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_write_for_a_plugin_instance_that_is_gone_stores_no_row()
    {
        await using var w = await NewWorldAsync();
        var gone = Guid.NewGuid();

        await FluentActions.Awaiting(() => w.WithStoreAsync(store =>
                store.SetKeyAsync(w.DeviceId, gone, "isExposed", "true", At, CancellationToken.None)))
            .Should().ThrowAsync<IntegrationConfigurationException>();
        await w.WithStoreAsync(async store =>
        {
            await store.ReplacePluginKeysAsync(w.DeviceId, gone, """{"zone":"hall"}""", At, CancellationToken.None);
            return true;
        });

        (await w.RowAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_bridge_reads_its_keys_beside_a_wrapped_plugin_document_that_the_plugin_still_reads_back()
    {
        await using var w = await NewWorldAsync();
        await w.Plugin().SetAsync(w.DeviceId, Json("[1,2]"), CancellationToken.None);
        await BridgeSetAsync(w, "isExposed", "true");
        await BridgeSetAsync(w, "matterBridgeName", "\"Korytarz\"");

        var seenByBridge = await w.Bridge().GetAllAsync(CancellationToken.None);
        using var seenByPlugin = await w.Plugin().GetAsync(w.DeviceId, CancellationToken.None);

        MatterBridgeStateLoader.ExposureOf(seenByBridge.GetValueOrDefault(w.DeviceId)).Should().NotBeNull();
        seenByBridge[w.DeviceId]!.RootElement.GetProperty("matterBridgeName").GetString().Should().Be("Korytarz");
        SameJson(seenByPlugin!.RootElement, "[1,2]");
    }

    [Fact]
    public async Task Plugin_delete_on_a_row_that_holds_only_host_keys_changes_nothing()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "isExposed", "true");

        var changed = await w.WithStoreAsync(store => store.ClearPluginKeysAsync(w.DeviceId, At, CancellationToken.None));

        changed.Should().BeFalse();
        (await w.BlobAsync())!.Value.GetProperty("isExposed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Releasing_a_plugin_instance_moves_a_row_to_the_best_priority_surviving_source()
    {
        await using var w = await NewWorldAsync();
        var first = await w.AddSecondSourceAsync("ext-2");
        await w.AddSecondSourceAsync("ext-3");
        await BridgeSetAsync(w, "isExposed", "true");

        await w.ReleaseAsync(w.InstanceId);

        (await w.RowAsync())!.PluginInstanceId.Should().Be(first, "the source attached first has the better priority");
    }

    [Fact]
    public async Task Releasing_a_plugin_instance_removes_a_row_with_host_keys_when_no_source_survives()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "isExposed", "true");

        await w.ReleaseAsync(w.InstanceId);

        (await w.RowAsync()).Should().BeNull("nothing is left that could own the row");
    }

    [Fact]
    public async Task Releasing_a_plugin_instance_removes_a_surviving_sources_row_that_holds_only_plugin_keys()
    {
        await using var w = await NewWorldAsync();
        await w.AddSecondSourceAsync();
        await w.Plugin().SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);

        await w.ReleaseAsync(w.InstanceId);

        (await w.RowAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_bridge_toggle_racing_a_plugin_delete_is_kept_and_the_plugin_keys_do_not_survive()
    {
        await using var w = await NewWorldAsync();
        var plugin = w.Plugin();

        for (var round = 0; round < 25; round++)
        {
            await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
            await BridgeSetAsync(w, "isExposed", "false");

            await Task.WhenAll(
                plugin.DeleteAsync(w.DeviceId, CancellationToken.None),
                BridgeSetAsync(w, "isExposed", "true"));

            var blob = (await w.BlobAsync())!.Value;
            blob.GetProperty("isExposed").GetBoolean().Should().BeTrue($"round {round}: the owner's toggle is never lost");
            blob.TryGetProperty("zone", out _).Should().BeFalse($"round {round}: the plugin's keys do not outlive its delete");
        }
    }

    [Fact]
    public async Task A_bridge_write_racing_an_uninstall_is_kept_on_the_row_the_uninstall_moves()
    {
        await using var w = await NewWorldAsync();
        var other = await w.AddSecondSourceAsync();
        var plugin = w.Plugin();

        for (var round = 0; round < 25; round++)
        {
            await plugin.SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
            await BridgeSetAsync(w, "isExposed", "true");

            await Task.WhenAll(
                w.ReleaseAsync(w.InstanceId),
                BridgeSetAsync(w, "matterBridgeName", $"\"name-{round}\""));

            var row = await w.RowAsync();
            row!.PluginInstanceId.Should().Be(other, $"round {round}: the row follows the surviving source");
            var blob = row.MetadataJson!.RootElement;
            blob.GetProperty("matterBridgeName").GetString().Should().Be($"name-{round}");
            blob.GetProperty("isExposed").GetBoolean().Should().BeTrue();
            blob.TryGetProperty("zone", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Concurrent_plugin_and_bridge_writes_on_separate_connections_lose_no_key()
    {
        await using var w = await NewWorldAsync();
        var plugin = w.Plugin();

        for (var round = 0; round < 25; round++)
        {
            var name = $"\"name-{round}\"";
            await Task.WhenAll(
                plugin.SetAsync(w.DeviceId, Json($$"""{"zone":"z{{round}}"}"""), CancellationToken.None),
                BridgeSetAsync(w, "matterBridgeName", name),
                BridgeSetAsync(w, "isExposed", round % 2 == 0 ? "true" : "false"));

            var blob = (await w.BlobAsync())!.Value;
            blob.GetProperty("zone").GetString().Should().Be($"z{round}");
            blob.GetProperty("matterBridgeName").GetString().Should().Be($"name-{round}");
            blob.GetProperty("isExposed").GetBoolean().Should().Be(round % 2 == 0);
        }
    }

    [Fact]
    public async Task Two_set_keys_racing_to_create_the_row_keep_both_keys()
    {
        await using var w = await NewWorldAsync();

        for (var round = 0; round < 30; round++)
        {
            await using (var scope = w.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceCloudExposures
                    .Where(m => m.LogicalDeviceId == w.DeviceId).ExecuteDeleteAsync();
            }

            var results = await Task.WhenAll(
                w.WithStoreAsync(store => store.SetKeyAsync(w.DeviceId, w.InstanceId, "matterBridgeName", $"\"n{round}\"", At, CancellationToken.None)),
                w.WithStoreAsync(store => store.SetKeyAsync(w.DeviceId, w.InstanceId, "isExposed", "true", At, CancellationToken.None)));

            var blob = (await w.BlobAsync())!.Value;
            SameJson(blob, $$"""{"matterBridgeName":"n{{round}}","isExposed":true}""");
            results.Any(r => JsonNode.DeepEquals(JsonNode.Parse(r.RootElement.GetRawText()), JsonNode.Parse(blob.GetRawText()))).Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_set_key_queues_behind_an_uncommitted_writer_of_the_row_and_merges_onto_its_result()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "matterBridgeName", "\"first\"");
        var holder = await HoldRowAsync(w, """{"matterBridgeName":"first","isExposed":false}""");
        await using (holder)
        {
            var queued = BridgeSetAsync(w, "matterBridgeZone", "\"hall\"");
            await WaitUntilQueuedAsync(w, queued);
            queued.IsCompleted.Should().BeFalse("the row is locked by the other writer until it commits");
            await holder.CommitAsync();
            await queued.WaitAsync(TimeSpan.FromSeconds(10));
        }

        SameJson((await w.BlobAsync())!.Value, """{"matterBridgeName":"first","isExposed":false,"matterBridgeZone":"hall"}""");
    }

    [Fact]
    public async Task A_key_removal_queues_behind_an_uncommitted_writer_of_the_row_and_returns_the_merged_blob()
    {
        await using var w = await NewWorldAsync();
        await BridgeSetAsync(w, "matterBridgeName", "\"first\"");
        var holder = await HoldRowAsync(w, """{"matterBridgeName":"first","isExposed":true,"matterBridgeZone":"hall"}""");
        JsonDocument returned;
        await using (holder)
        {
            var queued = w.WithStoreAsync(store => store.SetKeyAsync(w.DeviceId, w.InstanceId, "matterBridgeName", null, At, CancellationToken.None));
            await WaitUntilQueuedAsync(w, queued);
            queued.IsCompleted.Should().BeFalse("the row is locked by the other writer until it commits");
            await holder.CommitAsync();
            returned = await queued.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var expected = """{"isExposed":true,"matterBridgeZone":"hall"}""";
        SameJson((await w.BlobAsync())!.Value, expected);
        SameJson(returned.RootElement, expected);
    }

    [Fact]
    public async Task Clearing_one_devices_plugin_keys_leaves_every_other_device_alone()
    {
        await using var w = await NewWorldAsync();
        var neighbour = Guid.NewGuid();
        await using (var scope = w.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var source = new DeviceSource(w.InstanceId, "ext-neighbour", "Light", null, At);
            db.LogicalDevices.Add(new LogicalDevice(neighbour, "Light", "Other lamp", null, source, At));
            await db.SaveChangesAsync();
        }

        await w.Plugin().SetAsync(w.DeviceId, Json("""{"zone":"hall"}"""), CancellationToken.None);
        await w.WithStoreAsync(async store =>
        {
            await store.ReplacePluginKeysAsync(neighbour, w.InstanceId, """{"zone":"attic"}""", At, CancellationToken.None);
            return true;
        });

        var changed = await w.WithStoreAsync(store => store.ClearPluginKeysAsync(w.DeviceId, At, CancellationToken.None));

        changed.Should().BeTrue();
        (await w.RowAsync()).Should().BeNull();
        await using var check = w.Services.CreateAsyncScope();
        var kept = await check.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceCloudExposures.AsNoTracking()
            .SingleAsync(m => m.LogicalDeviceId == neighbour);
        SameJson(kept.MetadataJson!.RootElement, """{"zone":"attic"}""");
    }

    private sealed class HeldRow(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public Task CommitAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private static async Task<HeldRow> HoldRowAsync(World w, string blob)
    {
        var connection = new NpgsqlConnection(await ConnectionStringAsync(w));
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using var update = new NpgsqlCommand(
            "UPDATE integration.device_cloud_exposure SET metadata_json = @blob::jsonb WHERE logical_device_id = @id", connection, transaction);
        update.Parameters.AddWithValue("blob", blob);
        update.Parameters.AddWithValue("id", w.DeviceId);
        (await update.ExecuteNonQueryAsync()).Should().Be(1);
        return new HeldRow(connection, transaction);
    }

    private static async Task<string> ConnectionStringAsync(World w)
    {
        await using var scope = w.Services.CreateAsyncScope();
        return scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Database.GetConnectionString()!;
    }

    private static async Task WaitUntilQueuedAsync(World w, Task write)
    {
        await using var probe = new NpgsqlConnection(await ConnectionStringAsync(w));
        await probe.OpenAsync();
        await using var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type IN ('Lock', 'LockManager') AND query ILIKE '%device_cloud_exposure%'", probe);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!write.IsCompleted && (long)(await waiting.ExecuteScalarAsync())! == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
    }
}

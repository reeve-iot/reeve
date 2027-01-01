using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.ClusterHost.Devices;

[Collection("IntegrationTests")]
public sealed class DevicesAcrossReplicasTests(ReeveApiFactory factory)
{
    private readonly HttpClient client = factory.CreateClient();

    [Fact]
    public async Task A_merge_on_the_host_reaches_the_replicas_names_and_index()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var target = await factory.CreateLogicalDeviceAsync("Light", "Target", null, plugin, "ext-1");
        var absorbed = await factory.CreateLogicalDeviceAsync("Light", "Absorbed", null, plugin, "ext-2");
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        (await client.PostAsync($"api/logical-devices/{target}/merge/{absorbed}", null)).EnsureSuccessStatusCode();

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => (state.NameOf(target), state.NameOf(absorbed))).Should().Be(("Target", null));
        await EventuallyAsync(replica, index => index.TryGet(plugin, "ext-2", out var owned) && owned.LogicalDeviceId == target);
    }

    [Fact]
    public async Task A_detach_on_the_host_reaches_the_replicas_names_and_index()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var target = await factory.CreateLogicalDeviceAsync("Light", "Target", null, plugin, "ext-1");
        var absorbed = await factory.CreateLogicalDeviceAsync("Light", "Absorbed", null, plugin, "ext-2");
        (await client.PostAsync($"api/logical-devices/{target}/merge/{absorbed}", null)).EnsureSuccessStatusCode();
        var sourceId = (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{target}"))!.Sources.Single(s => s.ExternalId == "ext-2").Id;
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        var response = await client.PostAsync($"api/logical-devices/{target}/sources/{sourceId}/detach", null);
        response.EnsureSuccessStatusCode();
        var detached = (await response.Content.ReadFromJsonAsync<DetachedLogicalDeviceDto>())!.NewLogicalDeviceId;

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.NameOf(detached)).Should().NotBeNull("the new device is in the state");
        await EventuallyAsync(replica, index => index.TryGet(plugin, "ext-2", out var owned) && owned.LogicalDeviceId == detached);
    }

    [Fact]
    public async Task A_remove_on_the_host_reaches_the_replicas_names_and_index()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var doomed = await factory.CreateLogicalDeviceAsync("Light", "Doomed", null, plugin, "ext-1");
        var kept = await factory.CreateLogicalDeviceAsync("Light", "Kept", null, plugin, "ext-2");
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        (await client.DeleteAsync($"api/logical-devices/{doomed}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => (state.NameOf(doomed), state.NameOf(kept))).Should().Be((null, "Kept"));
        await EventuallyAsync(replica, index => !index.TryGet(plugin, "ext-1", out _) && index.TryGet(plugin, "ext-2", out _));
    }

    [Fact]
    public async Task Two_instances_reporting_one_external_id_are_both_indexed_on_the_replica()
    {
        await PrepareAsync();
        var first = await factory.CreatePluginInstanceAsync("test", "First Plugin");
        var second = await factory.CreatePluginInstanceAsync("test", "Second Plugin");
        var firstDevice = await factory.CreateLogicalDeviceAsync("Light", "First", null, first, "shared");
        var secondDevice = await factory.CreateLogicalDeviceAsync("Light", "Second", null, second, "shared");
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        await EventuallyAsync(replica, index =>
            index.TryGet(first, "shared", out var a) && a.LogicalDeviceId == firstDevice
            && index.TryGet(second, "shared", out var b) && b.LogicalDeviceId == secondDevice);
    }

    [Fact]
    public async Task A_rename_on_the_host_is_the_name_the_replica_reads_in_its_next_action()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Light", "kitchen", null, plugin, "ext-1");
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var devices = replica.Services.GetRequiredService<IConfigView<DeviceState>>();
        await EventuallyAsync(() => devices.TryGet()?.NameOf(device) == "kitchen");

        (await client.PutAsJsonAsync($"api/logical-devices/{device}/name", new RenameLogicalDeviceRequest("galley")))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.NameOf(device)).Should().Be("galley");
        await EventuallyAsync(() => devices.TryGet()?.NameOf(device) == "galley");
    }

    [Fact]
    public async Task A_detach_on_the_host_rebuilds_the_replicas_cached_ingest_view()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var target = await factory.CreateLogicalDeviceAsync("Light", "Target", null, plugin, "ext-1");
        var absorbed = await factory.CreateLogicalDeviceAsync("Light", "Absorbed", null, plugin, "ext-2");
        (await client.PostAsync($"api/logical-devices/{target}/merge/{absorbed}", null)).EnsureSuccessStatusCode();
        var sourceId = (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{target}"))!.Sources.Single(s => s.ExternalId == "ext-2").Id;
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var views = replica.Services.GetRequiredService<DeviceIngestViewCache>();
        var devices = replica.Services.GetRequiredService<IConfigView<DeviceState>>();
        await EventuallyAsync(() => SourcesOf(target) == 2);
        (await views.GetAsync(target, CancellationToken.None))!.Sources.Should().HaveCount(2);

        (await client.PostAsync($"api/logical-devices/{target}/sources/{sourceId}/detach", null)).EnsureSuccessStatusCode();

        await EventuallyAsync(() => SourcesOf(target) == 1);
        (await views.GetAsync(target, CancellationToken.None))!.Sources.Should().ContainSingle(
            "the cached view carried the detached source until the replica had the new state of the device");

        int SourcesOf(Guid id) => devices.TryGet() is { } state && state.TryGetRecord(id, out var record) ? record.Sources.Length : 0;
    }

    [Fact]
    public async Task A_report_taken_on_the_host_is_in_the_bulk_read_of_the_replica_before_it_is_stored()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        var sourceId = (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{device}"))!.Sources.Single().Id;
        var reportedAt = DateTimeOffset.UtcNow;
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(
            connection,
            """
            INSERT INTO core.device_current_states (device_source_id, raw_payload_json) VALUES (@source, '{"marker":1}');
            INSERT INTO core.device_last_reports (device_source_id, captured_at_utc, last_seen_at_utc, state_version)
            VALUES (@source, now() - interval '1 minute', now() - interval '1 minute', 1)
            """,
            sourceId);
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        await factory.AwaitAppliedAsync(replica.Services);
        await using var held = await connection.BeginTransactionAsync();
        await ExecuteAsync(
            connection,
            """
            SELECT 1 FROM core.device_current_states WHERE device_source_id = @source FOR UPDATE;
            SELECT 1 FROM core.device_last_reports WHERE device_source_id = @source FOR UPDATE
            """,
            sourceId);

        await factory.Services.GetRequiredService<ILiveDeviceStates>().ReportAsync(
            device, [new DeviceReport(sourceId, """{"marker":2}""", null, reportedAt, null, [])], CancellationToken.None);
        var bulk = await replica.Client.GetFromJsonAsync<JsonElement>($"api/devices/bulk?ids={device}");

        bulk.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("state").GetProperty("marker").GetInt32().Should().Be(2);
        await using var stored = new NpgsqlCommand(
            "SELECT raw_payload_json->>'marker' FROM core.device_current_states WHERE device_source_id = @source", connection);
        stored.Parameters.AddWithValue("source", sourceId);
        (await stored.ExecuteScalarAsync()).Should().Be("1");
        await held.RollbackAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, Guid sourceId)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source", sourceId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
    }

    private static T Read<T>(ReplicaHost replica, Func<DeviceState, T> read) =>
        read(replica.Services.GetRequiredService<IConfigView<DeviceState>>().Current);

    private static Task EventuallyAsync(ReplicaHost replica, Func<IPluginDeviceOwnershipIndex, bool> condition)
    {
        var index = replica.Services.GetRequiredService<IPluginDeviceOwnershipIndex>();
        return EventuallyAsync(() => condition(index));
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(ReplicaHost.Wait);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }
}

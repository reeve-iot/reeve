using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.ClusterHost.Devices;

[Collection("IntegrationTests")]
public sealed class DeviceReconcilerReplicaTests(ReeveApiFactory factory)
{
    private readonly HttpClient client = factory.CreateClient();

    [Fact]
    public async Task A_merge_on_the_host_reaches_the_replicas_names_and_index_when_acknowledged()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var target = await factory.CreateLogicalDeviceAsync("Light", "Target", null, plugin, "ext-1");
        var absorbed = await factory.CreateLogicalDeviceAsync("Light", "Absorbed", null, plugin, "ext-2");
        await using var replica = await FencedReplica.StartServingAsync(factory);

        (await client.PostAsync($"api/logical-devices/{target}/merge/{absorbed}", null)).EnsureSuccessStatusCode();

        (await ReadAsync(replica, state => (state.NameOf(target), state.NameOf(absorbed)))).Should().Be(("Target", null));
        await EventuallyAsync(replica, index => index.TryGet(plugin, "ext-2", out var owned) && owned.LogicalDeviceId == target);
    }

    [Fact]
    public async Task A_detach_on_the_host_reaches_the_replicas_names_and_index_when_acknowledged()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var target = await factory.CreateLogicalDeviceAsync("Light", "Target", null, plugin, "ext-1");
        var absorbed = await factory.CreateLogicalDeviceAsync("Light", "Absorbed", null, plugin, "ext-2");
        (await client.PostAsync($"api/logical-devices/{target}/merge/{absorbed}", null)).EnsureSuccessStatusCode();
        var sourceId = (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{target}"))!.Sources.Single(s => s.ExternalId == "ext-2").Id;
        await using var replica = await FencedReplica.StartServingAsync(factory);

        var response = await client.PostAsync($"api/logical-devices/{target}/sources/{sourceId}/detach", null);
        response.EnsureSuccessStatusCode();
        var detached = (await response.Content.ReadFromJsonAsync<DetachedLogicalDeviceDto>())!.NewLogicalDeviceId;

        (await ReadAsync(replica, state => state.NameOf(detached))).Should().NotBeNull("the new device is in the state the response waited for");
        await EventuallyAsync(replica, index => index.TryGet(plugin, "ext-2", out var owned) && owned.LogicalDeviceId == detached);
    }

    [Fact]
    public async Task A_remove_on_the_host_reaches_the_replicas_names_and_index_when_acknowledged()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var doomed = await factory.CreateLogicalDeviceAsync("Light", "Doomed", null, plugin, "ext-1");
        var kept = await factory.CreateLogicalDeviceAsync("Light", "Kept", null, plugin, "ext-2");
        await using var replica = await FencedReplica.StartServingAsync(factory);

        (await client.DeleteAsync($"api/logical-devices/{doomed}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ReadAsync(replica, state => (state.NameOf(doomed), state.NameOf(kept)))).Should().Be((null, "Kept"));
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
        await using var replica = await FencedReplica.StartServingAsync(factory);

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
        await using var replica = await FencedReplica.StartServingAsync(factory);
        var devices = replica.Services.GetRequiredService<IConfigView<DeviceState>>();
        await EventuallyAsync(() => devices.TryGet()?.NameOf(device) == "kitchen");

        (await client.PutAsJsonAsync($"api/logical-devices/{device}/name", new RenameLogicalDeviceRequest("galley")))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ReadAsync(replica, state => state.NameOf(device))).Should().Be("galley");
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
        await using var replica = await FencedReplica.StartServingAsync(factory);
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

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
    }

    private static async Task<T> ReadAsync<T>(FencedReplica replica, Func<DeviceState, T> read)
    {
        var runner = replica.Services.GetRequiredService<IConfigActionRunner>();
        var view = replica.Services.GetRequiredService<IConfigView<DeviceState>>();
        T result = default!;
        var ran = await runner.TryRunAsync(_ =>
        {
            result = read(view.TryGet() ?? throw new InvalidOperationException("The replica holds no device state."));
            return Task.CompletedTask;
        }, CancellationToken.None);
        ran.Should().BeTrue();
        return result;
    }

    private static Task EventuallyAsync(FencedReplica replica, Func<IPluginDeviceOwnershipIndex, bool> condition)
    {
        var index = replica.Services.GetRequiredService<IPluginDeviceOwnershipIndex>();
        return EventuallyAsync(() => condition(index));
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(FencedReplica.Wait);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }
}

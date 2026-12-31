using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

[Collection("IntegrationTests")]
public sealed class MatterBridgeAcrossReplicasTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_device_exposure_set_on_the_host_is_in_the_replicas_state()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        Read(replica, state => state.ExposedDevices.ContainsKey(lamp)).Should().BeFalse();

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.ExposedDevices.ContainsKey(lamp)).Should().BeTrue();
    }

    [Fact]
    public async Task An_exported_name_set_on_the_host_is_in_the_replicas_state()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}/exported-name", new UpdateMatterBridgeDeviceNameRequest("Reading lamp")))
            .EnsureSuccessStatusCode();

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.ExposedDevices[lamp].ExportedName).Should().Be("Reading lamp");
    }

    [Fact]
    public async Task Bridge_options_saved_on_the_host_are_in_the_replicas_state()
    {
        await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(false, "replica-instance", null, false)))
            .EnsureSuccessStatusCode();

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.Options.InstanceId).Should().Be("replica-instance");
    }

    [Fact]
    public async Task A_save_from_a_page_that_still_sends_ids_and_a_label_is_accepted()
    {
        await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);

        (await host.PutAsJsonAsync("api/integrations/matter-bridge", new
        {
            Enabled = false,
            InstanceId = "older-page",
            BridgeIdentityId = (Guid?)null,
            VendorId = 0xFFF2,
            ProductId = 0x8005,
            FabricLabel = "Home",
            ExposeCoordinators = false,
        })).EnsureSuccessStatusCode();

        await factory.AwaitAppliedAsync(replica.Services);
        Read(replica, state => state.Options.InstanceId).Should().Be("older-page");
    }

    [Fact]
    public async Task A_device_exposure_set_on_the_host_is_in_the_gate_of_the_link_on_another_replica()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        await using var peer = await ReplicaHost.StartServingAsync(factory);
        await SaveOptionsAsync("peer-instance");
        await ConnectedBridge.ConnectAsync(peer.Services);
        var link = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "peer-instance");
        link.ExposedVisibleDevicesForTest.Should().NotContainKey(lamp);

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();

        await EventuallyAsync(() => link.ExposedVisibleDevicesForTest.ContainsKey(lamp));
    }

    [Fact]
    public async Task Bridge_options_changed_on_the_host_replace_the_link_on_another_replica()
    {
        await PrepareAsync();
        await using var peer = await ReplicaHost.StartServingAsync(factory);
        await SaveOptionsAsync("first-instance");
        await ConnectedBridge.ConnectAsync(peer.Services);
        var first = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "first-instance");

        await SaveOptionsAsync("second-instance");

        var second = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "second-instance");
        second.Should().NotBeSameAs(first);
    }

    private async Task SaveOptionsAsync(string instanceId) =>
        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, instanceId, TestAuthHandler.UserId, false)))
            .EnsureSuccessStatusCode();

    private static async Task<MatterBridgeIntegrationHost.RunningLink> LinkOfAsync(
        IServiceProvider replica, Func<MatterBridgeIntegrationHost.RunningLink, bool> match)
    {
        var integrationHost = replica.GetRequiredService<MatterBridgeIntegrationHost>();
        MatterBridgeIntegrationHost.RunningLink? held = null;
        await EventuallyAsync(() => (held = integrationHost.LinkForTest) is { } running && match(running));
        return held!;
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(ReplicaHost.Wait);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-matter", SeedIds.AdministratorRoleId, true);
    }

    private static T Read<T>(ReplicaHost replica, Func<MatterBridgeState, T> read) =>
        read(replica.Services.GetRequiredService<IConfigView<MatterBridgeState>>().Current);
}

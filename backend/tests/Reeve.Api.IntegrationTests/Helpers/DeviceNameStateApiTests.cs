using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Requests;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class DeviceNameStateApiTests(ReeveApiFactory factory) : IAsyncLifetime, IDisposable
{
    private readonly HttpClient _client = factory.CreateClient();
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    private async Task<string?> NameOfAsync(Guid id)
    {
        var runner = factory.Services.GetRequiredService<IConfigActionRunner>();
        var view = factory.Services.GetRequiredService<IConfigView<DeviceState>>();
        string? name = null;
        var ran = await runner.TryRunAsync(_ =>
        {
            name = (view.TryGet() ?? throw new InvalidOperationException("No device state.")).NameOf(id);
            return Task.CompletedTask;
        }, CancellationToken.None);
        ran.Should().BeTrue();
        return name;
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        factory.Clock.Reset();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the reset in Dispose runs from here.
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task A_rename_through_the_logical_device_endpoint_is_the_name_the_next_action_reads()
    {
        var id = await CreateDeviceAsync("kitchen");
        (await NameOfAsync(id)).Should().Be("kitchen");

        var response = await _client.PutAsJsonAsync(
            $"api/logical-devices/{id}/name", new RenameLogicalDeviceRequest("galley"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await NameOfAsync(id)).Should().Be("galley");
    }

    [Fact]
    public async Task A_rename_through_the_device_metadata_endpoint_is_the_name_the_next_action_reads()
    {
        var id = await CreateDeviceAsync("kitchen");
        (await NameOfAsync(id)).Should().Be("kitchen");
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-names", SeedIds.AdministratorRoleId, true);

        var response = await _client.PutAsJsonAsync(
            $"api/devices/{id}/metadata", new UpdateDeviceMetadataRequest("galley"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await NameOfAsync(id)).Should().Be("galley");
    }

    [Fact]
    public async Task A_deleted_device_has_no_name_in_the_next_action()
    {
        var id = await CreateDeviceAsync("kitchen");
        (await NameOfAsync(id)).Should().Be("kitchen");

        var response = await _client.DeleteAsync($"api/logical-devices/{id}");

        response.IsSuccessStatusCode.Should().BeTrue();
        (await NameOfAsync(id)).Should().BeNull();
    }

    private async Task<Guid> CreateDeviceAsync(string friendlyName)
    {
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin " + friendlyName);
        var id = await factory.CreateLogicalDeviceAsync("Light", friendlyName, null, pluginId, "ext-" + friendlyName);
        await factory.WaitForDeviceNameAsync(id, friendlyName);
        return id;
    }
}

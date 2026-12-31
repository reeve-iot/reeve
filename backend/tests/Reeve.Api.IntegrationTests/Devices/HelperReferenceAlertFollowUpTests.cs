using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Devices;

[Collection("IntegrationTests")]
public sealed class HelperReferenceAlertFollowUpTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly HttpClient client = factory.CreateClient();

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedBootstrapAdminAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("renamer", SeedIds.AdministratorRoleId);
    }

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_device_follow_ups_raise_the_alert_for_a_helper_whose_device_was_renamed()
    {
        var instanceId = await factory.CreateStoppedPluginInstanceAsync("zigbee2mqtt", "Zigbee");
        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync("0x01", "Kitchen", instanceId);
        await DeclareLightAsync(deviceId);
        await factory.AwaitAppliedAsync();
        await SucceedAsync(client.PostAsJsonAsync("api/helpers", new CreateHelperRequest(
            "ExpressionDerived", "warm", "Warm", null, "{}", null, "${device.Kitchen.light.isOn}", ResultType: "Boolean?")));

        await SucceedAsync(client.PutAsJsonAsync($"api/logical-devices/{deviceId}/name", new RenameLogicalDeviceRequest("Pantry")));
        await factory.AwaitAppliedAsync();
        (await factory.Services.GetRequiredService<IBackendCluster>().Grains.GetGrain<IMaintenanceGrain>(0)
            .RunNowAsync(DeviceFollowUpsStep.Name)).Should().BeOfType<StepRun.Completed>();

        await using var scope = factory.Services.CreateAsyncScope();
        var alert = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AlertRows.AsNoTracking()
            .SingleAsync(row => row.Active && row.Kind == HelperReferenceAlerts.Kind);
        alert.Message.Should().Contain("no device is named 'Kitchen'");
    }

    private async Task DeclareLightAsync(Guid deviceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var sourceId = await db.LogicalDevices.Where(device => device.Id == deviceId)
            .Select(device => device.ActiveSourceId).SingleAsync();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power")]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceId!.Value,
            JsonDocument.Parse("{}"),
            now,
            now,
            null,
            JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
    }

    private static async Task SucceedAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.IsSuccessStatusCode.Should().BeTrue($"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}

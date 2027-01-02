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
using ReeveWorkflow.Core.Expressions;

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
    public async Task The_device_follow_ups_raise_the_alert_for_an_expression_that_still_names_a_device()
    {
        var instanceId = await factory.CreateStoppedPluginInstanceAsync("zigbee2mqtt", "Zigbee");
        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync("0x01", "Kitchen", instanceId);
        await DeclareLightAsync(deviceId);
        await factory.AwaitAppliedAsync();
        await StoreNamedReferenceAsync("${device.Kitchen.light.isOn}");

        await SucceedAsync(client.PutAsJsonAsync($"api/logical-devices/{deviceId}/name", new RenameLogicalDeviceRequest("Pantry")));
        await factory.AwaitAppliedAsync();
        (await factory.Services.GetRequiredService<IBackendCluster>().Grains.GetGrain<IMaintenanceGrain>(0)
            .RunNowAsync(DeviceFollowUpsStep.Name)).Should().BeOfType<StepRun.Completed>();

        await using var scope = factory.Services.CreateAsyncScope();
        var alert = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AlertRows.AsNoTracking()
            .SingleAsync(row => row.Active && row.Kind == HelperReferenceAlerts.Kind);
        alert.Message.Should().Contain("names the device 'Kitchen'");
    }

    private async Task StoreNamedReferenceAsync(string expression)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var helper = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "warm", "Warm", "null", "{}", null,
            TestAuthHandler.UserId, now, resultType: "Boolean?");
        helper.SetExpression(expression, 100, now);
        db.Helpers.Add(helper);
        foreach (var key in ExpressionDependencyWalker.Instance.DependenciesFromSource(expression))
            db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helper.Id, key, now));
        await db.SaveChangesAsync();
    }

    private async Task DeclareLightAsync(Guid deviceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var device = await db.LogicalDevices.Include(row => row.Sources).SingleAsync(row => row.Id == deviceId);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power")]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.ActiveSourceId!.Value,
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

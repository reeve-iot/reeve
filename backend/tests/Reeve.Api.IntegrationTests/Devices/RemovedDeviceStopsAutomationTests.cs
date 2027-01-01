using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Api.IntegrationTests.Devices;

[Collection("IntegrationTests")]
public sealed class RemovedDeviceStopsAutomationTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string PluginType = "zigbee2mqtt";
    private const string ExternalId = "0x01";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly HttpClient client = factory.CreateClient();
    private Guid instanceId;
    private Guid deviceId;
    private Guid automationId;
    private Guid workflowId;

    public enum Removal
    {
        DeletedByAPerson,
        LastSourceDeleted,
        PluginInstanceDeleted,
        ReportedGoneByItsPlugin,
        MergedIntoAnother,
        OwnerDeleted,
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedBootstrapAdminAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("remover", SeedIds.AdministratorRoleId);
        instanceId = await factory.CreateStoppedPluginInstanceAsync(PluginType, "Zigbee");
        deviceId = await factory.CreateDeviceWithPluginInstanceAsync(ExternalId, "Hall lamp", instanceId);
        automationId = await CreateAutomationThatSwitchesTheDeviceAsync();
        await SettleAsync();
        (await RunsAsync()).Should().BeTrue();
    }

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(Removal.DeletedByAPerson)]
    [InlineData(Removal.LastSourceDeleted)]
    [InlineData(Removal.PluginInstanceDeleted)]
    [InlineData(Removal.ReportedGoneByItsPlugin)]
    [InlineData(Removal.MergedIntoAnother)]
    [InlineData(Removal.OwnerDeleted)]
    public async Task An_automation_stops_with_the_name_of_the_device_that_was_removed(Removal removal)
    {
        await RemoveAsync(removal);

        await Waits.UntilAsync(() => HeldForTheRemovedDeviceAsync(), "the automation of the removed device is held");
        (await RunsAsync()).Should().BeFalse();
        (await AutomationAsync()).IsEnabled.Should().BeTrue("only a person changes the switch");
    }

    [Theory]
    [InlineData(Removal.DeletedByAPerson)]
    [InlineData(Removal.LastSourceDeleted)]
    [InlineData(Removal.PluginInstanceDeleted)]
    [InlineData(Removal.ReportedGoneByItsPlugin)]
    [InlineData(Removal.MergedIntoAnother)]
    [InlineData(Removal.OwnerDeleted)]
    public async Task A_removed_device_that_had_lost_a_function_holds_its_automation_until_the_reference_is_repaired(Removal removal)
    {
        await LoseTheSwitchAsync();
        (await RunsAsync()).Should().BeFalse();

        await RemoveAsync(removal);

        await Waits.UntilAsync(() => HeldForTheRemovedDeviceAsync(), "the automation is held for the removed device");

        await RepairAsync();

        await Waits.UntilAsync(() => RunsAsync(), "the repaired automation runs");
    }

    [Fact]
    public async Task A_switched_off_automation_stays_off_after_its_removed_device_reference_is_repaired()
    {
        await SucceedAsync(client.PutAsJsonAsync($"api/automations/{automationId}/enabled", new SetEnabledRequest(false)));
        await LoseTheSwitchAsync();
        await RemoveAsync(Removal.DeletedByAPerson);
        await Waits.UntilAsync(() => HeldForTheRemovedDeviceAsync(), "the automation is held for the removed device");

        await RepairAsync();

        await Waits.UntilAsync(async () => !await HeldAsync(), "the repair lifts the holds");
        (await RunsAsync()).Should().BeFalse();
        (await AutomationAsync()).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_removal_that_is_rolled_back_stops_nothing()
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var device = await db.LogicalDevices.Include(row => row.Sources).SingleAsync(row => row.Id == deviceId);
            await LogicalDeviceRemoval.RemoveRowsAsync(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), device, CancellationToken.None);
            (await db.LogicalDevices.AsNoTracking().AnyAsync(row => row.Id == deviceId)).Should().BeFalse();
            await RunFollowUpsAsync();
            await transaction.RollbackAsync();
        }

        await RunFollowUpsAsync();

        ReeveApiFactory.ReadDeviceName(factory.Services, deviceId).Should().Be("Hall lamp");
        (await RunsAsync()).Should().BeTrue();
    }

    private async Task RepairAsync()
    {
        var replacement = await factory.CreateDeviceWithPluginInstanceAsync("0x03", "Desk lamp",
            await factory.CreateStoppedPluginInstanceAsync(PluginType, "Second Zigbee"));
        await SettleAsync();
        using var response = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Hall light", null, SwitchingOn(replacement), null, null, AutoPublish: true));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        (await response.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!.VersionPublished.Should().BeTrue(body);
    }

    private static string SwitchingOn(Guid device) => $$$"""
        {"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
        {"id":"set","blockTypeId":"SetProperty","position":{"x":1,"y":1},"configuration":{},"typeArguments":{"T":"Boolean"}}],
        "edges":[{"id":"e","sourceNodeId":"in","targetNodeId":"set","mappings":{
        "Target":{"type":"literal","literalValue":{"deviceId":"{{{device}}}","key":"light.isOn"}},
        "Value":{"type":"literal","literalValue":true} } }]}
        """;

    private async Task<bool> HeldAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AutomationHolds
            .AnyAsync(hold => hold.AutomationId == automationId);
    }

    private async Task RemoveAsync(Removal removal)
    {
        switch (removal)
        {
            case Removal.DeletedByAPerson:
                await SucceedAsync(client.DeleteAsync($"api/logical-devices/{deviceId}"));
                break;
            case Removal.LastSourceDeleted:
                await SucceedAsync(client.DeleteAsync($"api/devices/sources/{await SourceIdAsync()}"));
                break;
            case Removal.PluginInstanceDeleted:
                await SucceedAsync(client.DeleteAsync($"api/plugins/instances/{instanceId}"));
                break;
            case Removal.ReportedGoneByItsPlugin:
                await factory.Services.GetRequiredService<PluginInstanceManager>()
                    .CreateEventSink(instanceId, PluginType, factory.Services.GetRequiredService<DeviceIngestViewCache>())
                    .DeviceRemovedAsync(ExternalId, CancellationToken.None);
                break;
            case Removal.MergedIntoAnother:
                var target = await factory.CreateDeviceWithPluginInstanceAsync("0x02", "Ceiling lamp", instanceId);
                await SettleAsync();
                await SucceedAsync(client.PostAsync($"api/logical-devices/{target}/merge/{deviceId}", null));
                break;
            case Removal.OwnerDeleted:
                await SucceedAsync(client.DeleteAsync($"api/admin/users/{await GiveTheDeviceAnOwnerAsync()}"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(removal), removal, null);
        }
    }

    private async Task<Guid> CreateAutomationThatSwitchesTheDeviceAsync()
    {
        var workflow = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Hall light", null, SwitchingOn(deviceId), null, null));
        workflow.StatusCode.Should().Be(HttpStatusCode.Created, await workflow.Content.ReadAsStringAsync());
        workflowId = (await workflow.Content.ReadCreatedWorkflowAsync()).Id;
        var automation = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Hall light", null, workflowId, null,
            [new CreateAutomationTriggerRequest("Cron", """{"cronExpression":"0 0 1 1 *"}""")]));
        automation.StatusCode.Should().Be(HttpStatusCode.Created, await automation.Content.ReadAsStringAsync());
        return (await automation.Content.ReadFromJsonAsync<AutomationResponse>())!.Id;
    }

    private async Task LoseTheSwitchAsync()
    {
        var sourceId = await SourceIdAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var descriptor = JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(DeviceType.Light,
                [new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness")]),
            CapabilityDescriptorSerialization.Options);
        var now = DateTimeOffset.UtcNow;
        var state = await db.DeviceCurrentStates.SingleOrDefaultAsync(item => item.DeviceSourceId == sourceId);
        if (state is null) db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, now, now, capabilityDescriptorJson: descriptor));
        else state.UpdateCapabilityDescriptor(descriptor, now);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<IDeviceModelRevalidator>().RevalidateDeviceAsync(
            deviceId, RevalidationMode.Structural, null, null, CancellationToken.None);
    }

    private async Task<bool> RunsAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Automations
            .Where(AutomationRun.Rule).AnyAsync(row => row.Id == automationId);
    }

    private async Task<bool> HeldForTheRemovedDeviceAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AutomationHolds.AnyAsync(hold =>
            hold.AutomationId == automationId && hold.Reason == AutomationDisabledReasons.DeviceRemoved
            && hold.Detail == "Device 'Hall lamp' was removed.");
    }

    private async Task<Guid> GiveTheDeviceAnOwnerAsync()
    {
        var owner = await factory.CreateUserAsync("owner", SeedIds.HouseholdMemberRoleId);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.UserPresenceDevices.Add(new UserPresenceDevice(deviceId, owner, DeviceKind.Phone, null));
        await db.SaveChangesAsync();
        return owner;
    }

    private async Task<Guid> SourceIdAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceSources
            .Where(source => source.PluginInstanceId == instanceId).Select(source => source.Id).SingleAsync();
    }

    private async Task<Automation> AutomationAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Automations.AsNoTracking().SingleAsync(row => row.Id == automationId);
    }

    private IMaintenanceGrain Maintenance => factory.Services.GetRequiredService<IBackendCluster>().Grains.GetGrain<IMaintenanceGrain>(0);

    private async Task SettleAsync()
    {
        await factory.AwaitAppliedAsync();
        await RunFollowUpsAsync();
        await Waits.UntilAsync(
            async () => !(await Maintenance.GetStatusAsync()).Single(step => step.Name == DeviceFollowUpsStep.Name).Running,
            "the follow-ups asked for by the arrangement have run");
    }

    private async Task RunFollowUpsAsync() =>
        (await Maintenance.RunNowAsync(DeviceFollowUpsStep.Name)).Should().BeOfType<StepRun.Completed>();

    private static async Task SucceedAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.IsSuccessStatusCode.Should().BeTrue($"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}

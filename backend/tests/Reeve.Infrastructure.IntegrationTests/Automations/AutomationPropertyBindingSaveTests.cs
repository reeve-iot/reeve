using Reeve.Tests.Shared;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationPropertyBindingSaveTests
{
    private const string LampParameters = "[{\"name\":\"Lamp\",\"displayName\":\"Lamp\",\"type\":\"Property<Boolean>\",\"isRequired\":true}]";
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 18, 12, 0, 0, TimeSpan.Zero));

    private (AutomationService Service, ReeveDbContext Db) CreateService(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var service = new AutomationService(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), _clock, TestTriggerConfigProtector.Instance, new TriggerStateConditionRegistry([new StateChangeStateCondition(ScopeFactoryForTests.Handing(db))]), findings: new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), events: Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
        return (service, db);
    }

    private async Task<Guid> SeedWorkflowAsync(ReeveDbContext db, Guid userId)
    {
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", LampParameters, null, true, userId, _clock.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private Guid SeedDevice(ReeveDbContext db, string deviceType)
    {
        var id = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, id, $"0x{id:N}", "Device", deviceType, null, DeviceAvailability.Online, _clock.UtcNow);
        db.SaveChanges();
        return id;
    }

    private static string Lamp(Guid deviceId, string key) =>
        JsonSerializer.Serialize(new { Lamp = new { deviceId = deviceId.ToString("D"), key } });

    [Fact]
    public async Task A_binding_of_a_device_of_the_keys_type_saves()
    {
        var (service, db) = CreateService(nameof(A_binding_of_a_device_of_the_keys_type_saves));
        var userId = Guid.NewGuid();
        var workflowId = await SeedWorkflowAsync(db, userId);
        var lamp = SeedDevice(db, "Light");

        var saved = await service.CreateAutomationAsync(userId,
            new CreateAutomationRequest("Auto", null, workflowId, Lamp(lamp, "light.isOn"), []));

        saved.InputParametersJson.Should().Be(Lamp(lamp, "light.isOn"));
    }

    [Fact]
    public async Task A_binding_of_an_unknown_device_is_refused_at_create_and_nothing_is_stored()
    {
        var (service, db) = CreateService(nameof(A_binding_of_an_unknown_device_is_refused_at_create_and_nothing_is_stored));
        var userId = Guid.NewGuid();
        var workflowId = await SeedWorkflowAsync(db, userId);
        var unknown = SeedDevice(db, "Unknown");

        var act = () => service.CreateAutomationAsync(userId,
            new CreateAutomationRequest("Auto", null, workflowId, Lamp(unknown, "light.isOn"), []));

        (await act.Should().ThrowAsync<AutomationInputBindingRefusedException>())
            .Which.Should().Match<AutomationInputBindingRefusedException>(e => e.Code == "device.type-unknown" && e.Parameter == "Lamp");
        (await db.Automations.AsNoTracking().AnyAsync(a => a.WorkflowId == workflowId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_malformed_binding_is_refused_at_update_and_the_stored_inputs_stay()
    {
        var (service, db) = CreateService(nameof(A_malformed_binding_is_refused_at_update_and_the_stored_inputs_stay));
        var userId = Guid.NewGuid();
        var workflowId = await SeedWorkflowAsync(db, userId);
        var lamp = SeedDevice(db, "Light");
        var created = await service.CreateAutomationAsync(userId,
            new CreateAutomationRequest("Auto", null, workflowId, Lamp(lamp, "light.isOn"), []));

        var act = () => service.UpdateAutomationAsync(userId, created.Id,
            new UpdateAutomationRequest("Auto", null, workflowId, $"{{\"Lamp\":\"{lamp:D}:light.isOn\"}}"));

        (await act.Should().ThrowAsync<AutomationInputBindingRefusedException>()).Which.Code.Should().Be("property.target-malformed");
        (await db.Automations.AsNoTracking().SingleAsync(a => a.Id == created.Id)).InputParametersJson.Should().Be(Lamp(lamp, "light.isOn"));
    }

    [Fact]
    public async Task A_binding_of_a_device_of_another_type_is_refused_and_one_of_a_missing_device_saves()
    {
        var (service, db) = CreateService(nameof(A_binding_of_a_device_of_another_type_is_refused_and_one_of_a_missing_device_saves));
        var userId = Guid.NewGuid();
        var workflowId = await SeedWorkflowAsync(db, userId);
        var wall = SeedDevice(db, "Switch");

        var act = () => service.CreateAutomationAsync(userId,
            new CreateAutomationRequest("Auto", null, workflowId, Lamp(wall, "light.isOn"), []));

        (await act.Should().ThrowAsync<AutomationInputBindingRefusedException>()).Which.Code.Should().Be("property.key-not-in-catalogue");
        (await service.CreateAutomationAsync(userId,
            new CreateAutomationRequest("Auto", null, workflowId, Lamp(Guid.NewGuid(), "light.isOn"), []))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_trigger_on_a_declared_channel_of_an_offline_device_saves()
    {
        var (service, db) = CreateService(nameof(A_trigger_on_a_declared_channel_of_an_offline_device_saves));
        var userId = Guid.NewGuid();
        var workflowId = await SeedWorkflowAsync(db, userId);
        var wall = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, wall, $"0x{wall:N}", "Wall", "Switch", null, DeviceAvailability.Offline, _clock.UtcNow);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "left", "Left")],
            }]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(device.Sources.Single().Id, null, _clock.UtcNow, _clock.UtcNow,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();

        var saved = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId,
            Lamp(SeedDevice(db, "Light"), "light.isOn"),
            [new CreateAutomationTriggerRequest("StateChange",
                $$"""{"toValue":"true","deviceId":"{{wall}}","canonicalCapabilityKey":"switch.channels[0].isOn"}""")]));

        saved.Triggers.Should().ContainSingle();
    }

    [Fact]
    public async Task The_device_types_read_are_those_of_live_devices_with_no_type_read_as_unknown()
    {
        var (_, db) = CreateService(nameof(The_device_types_read_are_those_of_live_devices_with_no_type_read_as_unknown));
        var lamp = SeedDevice(db, "Light");
        var unknown = SeedDevice(db, "Unknown");
        var retired = SeedDevice(db, "Light");
        await db.LogicalDevices.Where(d => d.Id == retired)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RetiredAtUtc, (DateTimeOffset?)_clock.UtcNow));
        var missing = Guid.NewGuid();

        var types = await new PropertyTargetDeviceTypes(db).ReadLiveAsync([lamp, unknown, retired, missing], CancellationToken.None);

        types.Should().BeEquivalentTo(new Dictionary<Guid, DeviceType> { [lamp] = DeviceType.Light, [unknown] = DeviceType.Unknown });
    }
}

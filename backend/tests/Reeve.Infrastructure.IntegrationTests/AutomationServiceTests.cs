#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AutomationServiceTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));

    private (AutomationService service, Reeve.Infrastructure.Persistence.ReeveDbContext db, TriggerPluginRegistry registry) CreateService(string dbName, ITriggerPluginFactory[]? factories = null, IDeviceModelAlerts? alerts = null, IMachineRunStore? machineRuns = null)
    {
        var db = TestDbContextFactory.Create(dbName);
        var registry = new TriggerPluginRegistry(factories ?? [], []);
        var service = new AutomationService(db, WorkflowContextForTests.SharingStoreWith(db), _clock, registry, TestTriggerConfigProtector.For(registry), new TriggerStateConditionRegistry([new StateChangeStateCondition(ScopeFactoryForTests.Handing(db))]), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), alerts: alerts ?? Substitute.For<IDeviceModelAlerts>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: machineRuns ?? MachineRuns());
        return (service, db, registry);
    }

    private async Task<(Workflow workflow, Automation automation)> SeedAutomationAsync(
        Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid userId)
    {
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", "Desc", workflow.Id, null, true, false, userId, _clock.UtcNow, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return (workflow, automation);
    }

    [Fact]
    public async Task GetAutomationsAsync_returns_empty_when_no_automations_exist()
    {
        var (service, _, _) = CreateService(nameof(GetAutomationsAsync_returns_empty_when_no_automations_exist));

        var result = await service.GetAutomationsAsync(Guid.NewGuid());

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAutomationsAsync_returns_automations_with_trigger_count()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationsAsync_returns_automations_with_trigger_count));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "t1", "{}", true, _clock.UtcNow);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var result = await service.GetAutomationsAsync(userId);

        result.Should().ContainSingle(a => a.Id == automation.Id && a.TriggerCount == 1);
    }

    [Fact]
    public async Task UpdateAutomationAsync_updates_name_and_description()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_updates_name_and_description));
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var request = new UpdateAutomationRequest("New Name", "New Desc", workflow.Id, null);
        var result = await service.UpdateAutomationAsync(userId, automation.Id, request);

        result.Name.Should().Be("New Name");
        result.Description.Should().Be("New Desc");
    }

    [Fact]
    public async Task UpdateAutomationAsync_throws_when_automation_not_found()
    {
        var (service, _, _) = CreateService(nameof(UpdateAutomationAsync_throws_when_automation_not_found));
        var userId = Guid.NewGuid();

        var action = async () => await service.UpdateAutomationAsync(userId, Guid.NewGuid(),
            new UpdateAutomationRequest("X", null, Guid.NewGuid(), null));

        await action.Should().ThrowAsync<AutomationNotFoundException>();
    }

    [Fact]
    public async Task DeleteAutomationAsync_removes_automation_from_database()
    {
        var (service, db, _) = CreateService(nameof(DeleteAutomationAsync_removes_automation_from_database));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        await service.DeleteAutomationAsync(userId, automation.Id);

        db.Automations.Should().NotContain(a => a.Id == automation.Id);
    }

    [Fact]
    public async Task DeleteAutomationAsync_throws_when_automation_not_found()
    {
        var (service, _, _) = CreateService(nameof(DeleteAutomationAsync_throws_when_automation_not_found));

        var action = async () => await service.DeleteAutomationAsync(Guid.NewGuid(), Guid.NewGuid());

        await action.Should().ThrowAsync<AutomationNotFoundException>();
    }

    [Fact]
    public async Task DeleteAutomationAsync_clears_the_automation_disabled_alert()
    {
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (service, db, _) = CreateService(nameof(DeleteAutomationAsync_clears_the_automation_disabled_alert), alerts: alerts);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        await service.DeleteAutomationAsync(userId, automation.Id);

        await alerts.Received(1).AutomationDisabledClearedAsync(automation.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_enabling_clears_the_automation_disabled_alert_and_disabling_does_not()
    {
        var alerts = Substitute.For<IDeviceModelAlerts>();
        var (service, db, _) = CreateService(nameof(SetEnabledAsync_enabling_clears_the_automation_disabled_alert_and_disabling_does_not), alerts: alerts);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        await service.SetEnabledAsync(userId, automation.Id, false);
        await alerts.DidNotReceiveWithAnyArgs().AutomationDisabledClearedAsync(default, default);
        await service.SetEnabledAsync(userId, automation.Id, true);

        await alerts.Received(1).AutomationDisabledClearedAsync(automation.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabledAsync_and_DeleteAutomationAsync_succeed_when_the_alert_store_is_down()
    {
        var registry = Substitute.For<Reeve.Application.Alerts.IAlertRegistry>();
        registry.ClearAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException<bool>(new InvalidOperationException("alert store down")));
        var alerts = new Reeve.Infrastructure.Devices.ModelFindings.DeviceModelAlerts(Substitute.For<IDeviceModelFindingStore>(), registry,
            Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), _clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.ModelFindings.DeviceModelAlerts>.Instance);
        var (service, db, _) = CreateService(nameof(SetEnabledAsync_and_DeleteAutomationAsync_succeed_when_the_alert_store_is_down), alerts: alerts);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        await service.SetEnabledAsync(userId, automation.Id, false);

        var enabled = await service.SetEnabledAsync(userId, automation.Id, true);
        await service.DeleteAutomationAsync(userId, automation.Id);

        enabled.IsEnabled.Should().BeTrue();
        db.Automations.Any(a => a.Id == automation.Id).Should().BeFalse();
    }

    [Fact]
    public async Task SetEnabledAsync_disables_an_enabled_automation()
    {
        var (service, db, _) = CreateService(nameof(SetEnabledAsync_disables_an_enabled_automation));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.SetEnabledAsync(userId, automation.Id, false);

        result.IsEnabled.Should().BeFalse();
        db.Automations.Single(a => a.Id == automation.Id).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task SetEnabledAsync_throws_when_automation_not_found()
    {
        var (service, _, _) = CreateService(nameof(SetEnabledAsync_throws_when_automation_not_found));

        var action = async () => await service.SetEnabledAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        await action.Should().ThrowAsync<AutomationNotFoundException>();
    }

    [Fact]
    public async Task SetDebugModeAsync_enables_debug_mode()
    {
        var (service, db, _) = CreateService(nameof(SetDebugModeAsync_enables_debug_mode));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.SetDebugModeAsync(userId, automation.Id, true);

        result.IsDebugMode.Should().BeTrue();
        db.Automations.Single(a => a.Id == automation.Id).IsDebugMode.Should().BeTrue();
    }

    [Fact]
    public async Task SetDebugModeAsync_throws_when_automation_not_found()
    {
        var (service, _, _) = CreateService(nameof(SetDebugModeAsync_throws_when_automation_not_found));

        var action = async () => await service.SetDebugModeAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        await action.Should().ThrowAsync<AutomationNotFoundException>();
    }

    [Fact]
    public async Task AddTriggerAsync_adds_trigger_to_automation()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("test-trigger");
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_adds_trigger_to_automation), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("test-trigger", "{}"));

        result.TriggerTypeId.Should().Be("test-trigger");
        db.AutomationTriggers.Should().ContainSingle(t => t.AutomationId == automation.Id);
    }

    [Fact]
    public async Task AddTriggerAsync_throws_when_trigger_type_is_invalid()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_throws_when_trigger_type_is_invalid));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("unknown-trigger", "{}"));

        await action.Should().ThrowAsync<InvalidTriggerTypeException>();
    }

    [Fact]
    public async Task AddTriggerAsync_with_missing_required_config_throws()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("needs-config");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("cronExpression", "Cron", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_with_missing_required_config_throws), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("needs-config", "{}"));

        await action.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_with_non_json_config_throws()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("any-trigger");
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_with_non_json_config_throws), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("any-trigger", "this is not json"));

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AddTriggerAsync_with_valid_required_config_succeeds()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("needs-config");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("cronExpression", "Cron", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_with_valid_required_config_succeeds), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("needs-config", """{"cronExpression":"0 12 * * *"}"""));

        result.TriggerTypeId.Should().Be("needs-config");
    }

    private static ITriggerPluginFactory StateChangeFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("StateChange");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("toValue", "To Value", PluginConfigFieldType.Text, true, false, null, null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_neither_device_nor_helper_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_neither_device_nor_helper_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", """{"toValue":"on"}"""));

        await action.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_both_device_and_helper_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_both_device_and_helper_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"toValue":"on","deviceId":"{{Guid.NewGuid()}}","helperId":"{{Guid.NewGuid()}}"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        await action.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_deviceId_and_canonical_key_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_deviceId_and_canonical_key_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        var config = $$"""{"toValue":"on","deviceId":"{{deviceId}}","canonicalCapabilityKey":"sensor.motionDetected"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddTriggerAsync_StateChange_accepts_the_comparison_payload_the_editor_sends(bool withNullFromValue)
    {
        var (service, db, _) = CreateService(
            nameof(AddTriggerAsync_StateChange_accepts_the_comparison_payload_the_editor_sends) + withNullFromValue, [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        var config = withNullFromValue
            ? $$"""{"deviceId":"{{deviceId}}","fromValue":null,"toValue":"500","operator":"gt","canonicalCapabilityKey":"sensor.temperature"}"""
            : $$"""{"deviceId":"{{deviceId}}","toValue":"500","operator":"gt","canonicalCapabilityKey":"sensor.temperature"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
        db.AutomationTriggers.Should().ContainSingle();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_a_nonexistent_deviceId_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_a_nonexistent_deviceId_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"toValue":"on","deviceId":"{{Guid.NewGuid()}}","canonicalCapabilityKey":"sensor.motionDetected"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    private static ITriggerPluginFactory DeviceEventFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("deviceId", "Device ID", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("eventType", "Event Type", PluginConfigFieldType.Text, false, false, null, null),
            new PluginConfigField("buttonIndex", "Button Index", PluginConfigFieldType.Text, false, false, null, null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_DeviceEvent_with_a_nonexistent_deviceId_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_DeviceEvent_with_a_nonexistent_deviceId_throws), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"deviceId":"{{Guid.NewGuid()}}","eventType":"button.singleClick","buttonIndex":0}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("DeviceEvent", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_DeviceEvent_with_an_existing_deviceId_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_DeviceEvent_with_an_existing_deviceId_succeeds), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, "SceneController", typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","eventType":"button.singleClick","buttonIndex":0}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("DeviceEvent", config));

        result.TriggerTypeId.Should().Be("DeviceEvent");
    }

    private static ITriggerPluginFactory CameraObjectDetectedFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("CameraObjectDetected");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("deviceId", "Camera", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("objectClass", "What was seen", PluginConfigFieldType.Text, false, false, null, null),
            new PluginConfigField("zone", "Zone", PluginConfigFieldType.Text, false, false, null, null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_CameraObjectDetected_with_a_nonexistent_deviceId_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraObjectDetected_with_a_nonexistent_deviceId_throws), [CameraObjectDetectedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"deviceId":"{{Guid.NewGuid()}}","objectClass":"person"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraObjectDetected", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_CameraObjectDetected_with_an_existing_camera_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraObjectDetected_with_an_existing_camera_succeeds), [CameraObjectDetectedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Camera, typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","objectClass":"person","zone":"driveway"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraObjectDetected", config));

        result.TriggerTypeId.Should().Be("CameraObjectDetected");
    }

    private static ITriggerPluginFactory CameraPlateRecognizedFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("CameraPlateRecognized");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("deviceId", "Camera", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("plates", "Plates to watch", PluginConfigFieldType.LargeText, false, false, null, null),
            new PluginConfigField("matchMode", "When to fire", PluginConfigFieldType.Text, false, false, "inList", null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_CameraPlateRecognized_with_a_nonexistent_deviceId_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraPlateRecognized_with_a_nonexistent_deviceId_throws), [CameraPlateRecognizedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"deviceId":"{{Guid.NewGuid()}}","plates":"WX12345","matchMode":"inList"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraPlateRecognized", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_CameraPlateRecognized_with_an_existing_camera_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraPlateRecognized_with_an_existing_camera_succeeds), [CameraPlateRecognizedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Camera, typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","plates":"WX12345\nGD98765","matchMode":"notInList"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraPlateRecognized", config));

        result.TriggerTypeId.Should().Be("CameraPlateRecognized");
    }

    private static ITriggerPluginFactory CameraSoundDetectedFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("CameraSoundDetected");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("deviceId", "Camera", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("soundClass", "What was heard", PluginConfigFieldType.Text, false, false, null, null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_CameraSoundDetected_with_a_nonexistent_deviceId_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraSoundDetected_with_a_nonexistent_deviceId_throws), [CameraSoundDetectedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"deviceId":"{{Guid.NewGuid()}}","soundClass":"crying"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraSoundDetected", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_CameraSoundDetected_with_an_existing_camera_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraSoundDetected_with_an_existing_camera_succeeds), [CameraSoundDetectedFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Camera, typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","soundClass":"crying, scream"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraSoundDetected", config));

        result.TriggerTypeId.Should().Be("CameraSoundDetected");
    }

    private static ITriggerPluginFactory CameraMotionFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("CameraMotion");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("deviceId", "Camera", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("edge", "When", PluginConfigFieldType.Text, false, false, "started", null),
        });
        return factory;
    }

    [Fact]
    public async Task AddTriggerAsync_CameraMotion_with_an_unknown_edge_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraMotion_with_an_unknown_edge_throws), [CameraMotionFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Camera, typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","edge":"sideways"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraMotion", config));

        await action.Should().ThrowAsync<ArgumentException>().WithMessage("*unknown edge*");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Stopped", "cased")]
    [InlineData(" started ", "padded")]
    public async Task AddTriggerAsync_CameraMotion_accepts_an_edge_ignoring_case_and_padding(string edge, string variant)
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_CameraMotion_accepts_an_edge_ignoring_case_and_padding) + variant, [CameraMotionFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Camera, typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","edge":"{{edge}}"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("CameraMotion", config));

        result.TriggerTypeId.Should().Be("CameraMotion");
    }

    [Fact]
    public async Task GetAutomationAsync_reports_a_trigger_whose_device_no_longer_exists()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationAsync_reports_a_trigger_whose_device_no_longer_exists), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"deviceId":"{{Guid.NewGuid()}}","eventType":"button.singleClick","buttonIndex":0}""";
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "DeviceEvent", config, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var result = await service.GetAutomationAsync(userId, automation.Id);

        result.IsEnabled.Should().BeTrue("the automation still reads as healthy — that is the whole defect");
        result.Triggers.Should().ContainSingle().Which.HasMissingDeviceReference.Should().BeTrue();
    }

    [Fact]
    public async Task A_trigger_whose_device_is_removed_after_its_save_is_reported_and_must_be_rebound_to_save()
    {
        var (service, db, _) = CreateService(nameof(A_trigger_whose_device_is_removed_after_its_save_is_reported_and_must_be_rebound_to_save), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        static string Bound(Guid deviceId) => $$"""{"deviceId":"{{deviceId}}","eventType":"button.singleClick","buttonIndex":0}""";
        var removed = SeedCanonicalDevice(db, "SceneController", typedState: null);
        var present = SeedCanonicalDevice(db, "SceneController", typedState: null);

        var added = await service.AddTriggerAsync(userId, automation.Id, new CreateAutomationTriggerRequest("DeviceEvent", Bound(removed)));
        await db.LogicalDevices.Where(device => device.Id == removed).ExecuteDeleteAsync();
        var read = await service.GetAutomationAsync(userId, automation.Id);
        var keep = async () => await service.UpdateTriggerAsync(userId, automation.Id, added.Id, new UpdateAutomationTriggerRequest("DeviceEvent", Bound(removed)));
        await keep.Should().ThrowAsync<ArgumentException>().WithMessage("*does not exist*");
        var rebound = await service.UpdateTriggerAsync(userId, automation.Id, added.Id, new UpdateAutomationTriggerRequest("DeviceEvent", Bound(present)));

        added.HasMissingDeviceReference.Should().BeFalse();
        read.Triggers.Should().ContainSingle().Which.HasMissingDeviceReference.Should().BeTrue();
        rebound.HasMissingDeviceReference.Should().BeFalse();
    }

    [Fact]
    public async Task A_single_trigger_save_reports_a_helper_that_does_not_exist()
    {
        var (service, db, _) = CreateService(nameof(A_single_trigger_save_reports_a_helper_that_does_not_exist), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var added = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", $$"""{"toValue":"true","helperId":"{{Guid.NewGuid()}}"}"""));

        added.HasMissingDeviceReference.Should().BeTrue();
    }

    [Fact]
    public async Task GetAutomationAsync_does_not_report_a_trigger_whose_device_exists()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationAsync_does_not_report_a_trigger_whose_device_exists), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var deviceId = SeedCanonicalDevice(db, "SceneController", typedState: null);
        var config = $$"""{"deviceId":"{{deviceId}}","eventType":"button.singleClick","buttonIndex":0}""";
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "DeviceEvent", config, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var result = await service.GetAutomationAsync(userId, automation.Id);

        result.Triggers.Should().ContainSingle().Which.HasMissingDeviceReference.Should().BeFalse();
    }

    [Fact]
    public async Task GetAutomationsAsync_counts_triggers_whose_device_no_longer_exists()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationsAsync_counts_triggers_whose_device_no_longer_exists), [DeviceEventFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var liveDeviceId = SeedCanonicalDevice(db, "SceneController", typedState: null);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{liveDeviceId}}","eventType":"button.singleClick"}""", true, _clock.UtcNow));
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{Guid.NewGuid()}}","eventType":"button.singleClick"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var result = await service.GetAutomationsAsync(userId);

        var summary = result.Should().ContainSingle().Subject;
        summary.TriggerCount.Should().Be(2);
        summary.BrokenTriggerCount.Should().Be(1);
    }

    [Fact]
    public async Task A_removed_helper_trigger_and_a_removed_bound_input_are_reported_as_missing_references()
    {
        var (service, db, _) = CreateService(nameof(A_removed_helper_trigger_and_a_removed_bound_input_are_reported_as_missing_references), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var removedDevice = Guid.NewGuid();
        var removedHelper = Guid.NewGuid();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}",
            """[{"name":"lamp","displayName":"lamp","type":"Device","isRequired":true}]""", null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Hall", null, workflow.Id, $$"""{"lamp":"{{removedDevice}}"}""", true, false, userId, _clock.UtcNow, null);
        db.Automations.Add(automation);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange", $$"""{"helperId":"{{removedHelper}}","toValue":"true"}""", true, _clock.UtcNow);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var summary = (await service.GetAutomationsAsync(userId)).Should().ContainSingle().Subject;
        var detail = await service.GetAutomationAsync(userId, automation.Id);

        summary.BrokenTriggerCount.Should().Be(1);
        summary.MissingReferenceCount.Should().Be(2);
        detail.MissingReferences.Should().BeEquivalentTo(new[]
        {
            new MissingReferenceResponse($"trigger:{trigger.Id}", "helper", removedHelper),
            new MissingReferenceResponse("input:lamp", "device", removedDevice),
        });
        detail.Triggers.Should().ContainSingle().Which.HasMissingDeviceReference.Should().BeTrue();
    }

    [Fact]
    public async Task A_helper_trigger_and_a_bound_input_that_resolve_are_not_missing()
    {
        var (service, db, _) = CreateService(nameof(A_helper_trigger_and_a_bound_input_that_resolve_are_not_missing), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var device = SeedCanonicalDevice(db, "SceneController", typedState: null);
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, $"h{Guid.NewGuid():N}", "Away", "false", "{}", null, userId, _clock.UtcNow);
        db.Helpers.Add(helper);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}",
            """[{"name":"lamp","displayName":"lamp","type":"Device","isRequired":true}]""", null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Hall", null, workflow.Id, $$"""{"lamp":"{{device}}"}""", true, false, userId, _clock.UtcNow, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange", $$"""{"helperId":"{{helper.Id}}","toValue":"true"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var summary = (await service.GetAutomationsAsync(userId)).Should().ContainSingle().Subject;
        var detail = await service.GetAutomationAsync(userId, automation.Id);

        summary.MissingReferenceCount.Should().Be(0);
        summary.BrokenTriggerCount.Should().Be(0);
        detail.MissingReferences.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAutomationsAsync_does_not_count_triggers_that_reference_no_device()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationsAsync_does_not_count_triggers_that_reference_no_device));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "Cron", """{"cronExpression":"0 * * * *"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var result = await service.GetAutomationsAsync(userId);

        result.Should().ContainSingle().Which.BrokenTriggerCount.Should().Be(0);
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_device_without_canonical_key_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_device_without_canonical_key_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"toValue":"on","deviceId":"{{Guid.NewGuid()}}"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        await action.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_out_of_range_channel_index_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_out_of_range_channel_index_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Switch, TwoGangSwitch(), TwoGangSwitchDescriptor());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[9].isOn"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("switch.channels[9].isOn");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_in_range_channel_index_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_in_range_channel_index_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Switch, TwoGangSwitch(), TwoGangSwitchDescriptor());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[1].isOn"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_accepts_descriptor_declared_channel_missing_from_typed_state()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_accepts_descriptor_declared_channel_missing_from_typed_state), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var state = TwoGangSwitch() with
        {
            Channels = [new Reeve.Contracts.Devices.Canonical.SwitchChannel(0, IsOn: false, Label: "Left")],
        };
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Switch, state, TwoGangSwitchDescriptor());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[1].isOn"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_accepts_descriptor_declared_channel_before_typed_state_arrives()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_accepts_descriptor_declared_channel_before_typed_state_arrives), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Switch, typedState: null, descriptor: TwoGangSwitchDescriptor());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[1].isOn"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_unknown_canonical_key_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_unknown_canonical_key_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Light, LightThatIsOff());

        var config = $$"""{"toValue":"on","deviceId":"{{deviceId}}","canonicalCapabilityKey":"light.bogusKey"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("light.bogusKey");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_currently_valueless_canonical_key_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_currently_valueless_canonical_key_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Light, LightThatIsOff());

        var config = $$"""{"toValue":"50","deviceId":"{{deviceId}}","canonicalCapabilityKey":"light.brightness"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_on_device_without_canonical_state_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_on_device_without_canonical_state_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Light, typedState: null);

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"light.isOn"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Theory]
    [InlineData("chime.command", false)]
    [InlineData("chime.enabled", true)]
    public async Task AddTriggerAsync_StateChange_refuses_a_write_only_command_and_accepts_a_stateful_key(string key, bool accepted)
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_refuses_a_write_only_command_and_accepts_a_stateful_key) + key, [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var chime = new Reeve.Contracts.Devices.Canonical.ChimeDevice(
            Guid.NewGuid(), "0x00124b0022aa55ee", "Test Chime", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, Enabled: true);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Chime, chime);

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"{{key}}"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        if (accepted)
        {
            (await action()).TriggerTypeId.Should().Be("StateChange");
        }
        else
        {
            (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain(key);
            db.AutomationTriggers.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_on_scene_controller_button_throws()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_on_scene_controller_button_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.SceneController, ButtonRemote());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"scenecontroller.channels[0].isOn"}""";
        var action = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("DeviceEvent");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTriggerAsync_StateChange_on_scene_controller_battery_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_on_scene_controller_battery_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.SceneController, ButtonRemote());

        var config = $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"scenecontroller.batteryLow"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task UpdateTriggerAsync_StateChange_with_out_of_range_channel_index_throws()
    {
        var (service, db, _) = CreateService(nameof(UpdateTriggerAsync_StateChange_with_out_of_range_channel_index_throws), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, DeviceTypes.Switch, TwoGangSwitch(), TwoGangSwitchDescriptor());

        var created = await service.AddTriggerAsync(userId, automation.Id, new CreateAutomationTriggerRequest(
            "StateChange",
            $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[0].isOn"}"""));

        var action = async () => await service.UpdateTriggerAsync(userId, automation.Id, created.Id,
            new UpdateAutomationTriggerRequest(
                "StateChange",
                $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[9].isOn"}"""));

        await action.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Single().ConfigurationJson.Should().Contain("switch.channels[0].isOn");
    }

    private Guid SeedCanonicalDevice(
        Reeve.Infrastructure.Persistence.ReeveDbContext db,
        string deviceType,
        Reeve.Contracts.Devices.Canonical.CanonicalDevice? typedState,
        Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, $"0x{deviceId:N}", "Test Device", deviceType, null,
            DeviceAvailability.Online, _clock.UtcNow);

        var activeSourceId = device.Sources.First(source => source.Id == device.ActiveSourceId).Id;
        var typedStateDoc = typedState is null
            ? null
            : System.Text.Json.JsonSerializer.SerializeToDocument(typedState, typedState.GetType(), TypedStateSerializerOptions);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            activeSourceId, null, _clock.UtcNow, _clock.UtcNow, typedStateJson: typedStateDoc,
            capabilityDescriptorJson: descriptor is null
                ? null
                : System.Text.Json.JsonSerializer.SerializeToDocument(
                    descriptor, Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();
        return deviceId;
    }

    private static readonly System.Text.Json.JsonSerializerOptions TypedStateSerializerOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

    private static Reeve.Contracts.Devices.Canonical.SwitchDevice TwoGangSwitch() => new(
        Guid.NewGuid(), "0x00124b0022aa55bb", "Test Switch", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
        Channels: new[]
        {
            new Reeve.Contracts.Devices.Canonical.SwitchChannel(0, IsOn: false, Label: "Left"),
            new Reeve.Contracts.Devices.Canonical.SwitchChannel(1, IsOn: false, Label: "Right"),
        });

    private static Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor TwoGangSwitchDescriptor() => new(
        Reeve.Contracts.Devices.Canonical.DeviceType.Switch,
        [new Reeve.Contracts.Devices.Canonical.CapabilityAvailability(
            "switch.channels", Reeve.Contracts.Devices.Canonical.CapabilityKind.Channel, Controllable: true, "Channels")
        {
            Channels =
            [
                new Reeve.Contracts.Devices.Canonical.ChannelDeclaration(0, "left", "Left"),
                new Reeve.Contracts.Devices.Canonical.ChannelDeclaration(1, "right", "Right"),
            ],
        }]);

    private static Reeve.Contracts.Devices.Canonical.LightDevice LightThatIsOff() => new(
        Guid.NewGuid(), "0x00124b0022aa55cc", "Test Light", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
        IsOn: false);

    private static Reeve.Contracts.Devices.Canonical.SceneControllerDevice ButtonRemote() => new(
        Guid.NewGuid(), "0x00124b0022aa55dd", "Test Remote", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
        UnmappedProperties: null,
        BatteryLevel: 80d,
        BatteryLow: false,
        Buttons: new[]
        {
            new Reeve.Contracts.Devices.Canonical.ButtonChannel(0, Label: "Button 1"),
            new Reeve.Contracts.Devices.Canonical.ButtonChannel(1, Label: "Button 2"),
        });

    [Fact]
    public async Task AddTriggerAsync_StateChange_with_only_helperId_succeeds()
    {
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_StateChange_with_only_helperId_succeeds), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var config = $$"""{"toValue":"on","helperId":"{{Guid.NewGuid()}}"}""";
        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("StateChange", config));

        result.TriggerTypeId.Should().Be("StateChange");
    }

    [Fact]
    public async Task DeleteTriggerAsync_removes_trigger_from_automation()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("test-trigger");
        var (service, db, _) = CreateService(nameof(DeleteTriggerAsync_removes_trigger_from_automation), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "test-trigger", "{}", true, _clock.UtcNow);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        await service.DeleteTriggerAsync(userId, automation.Id, trigger.Id);

        db.AutomationTriggers.Should().NotContain(t => t.Id == trigger.Id);
    }

    [Fact]
    public async Task DeleteTriggerAsync_throws_when_trigger_not_found()
    {
        var (service, db, _) = CreateService(nameof(DeleteTriggerAsync_throws_when_trigger_not_found));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.DeleteTriggerAsync(userId, automation.Id, Guid.NewGuid());

        await action.Should().ThrowAsync<AutomationTriggerNotFoundException>();
    }

    [Fact]
    public async Task UpdateTriggerAsync_updates_trigger_configuration()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("test-trigger");
        var (service, db, _) = CreateService(nameof(UpdateTriggerAsync_updates_trigger_configuration), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "test-trigger", "{}", true, _clock.UtcNow);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var result = await service.UpdateTriggerAsync(userId, automation.Id, trigger.Id,
            new UpdateAutomationTriggerRequest("test-trigger", "{\"updated\":true}"));

        result.ConfigurationJson.Should().Be("{\"updated\":true}");
    }

    [Fact]
    public async Task GetExecutionsAsync_returns_empty_when_no_executions()
    {
        var (service, db, _) = CreateService(nameof(GetExecutionsAsync_returns_empty_when_no_executions));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.GetExecutionsAsync(userId, automation.Id);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetExecutionsAsync_returns_executions_for_automation()
    {
        var (service, db, _) = CreateService(nameof(GetExecutionsAsync_returns_executions_for_automation));
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var log = new WorkflowExecutionLog(Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _clock.UtcNow);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();

        var result = await service.GetExecutionsAsync(userId, automation.Id);

        result.Should().ContainSingle(e => e.Id == log.Id);
    }

    [Fact]
    public async Task A_refused_start_is_listed_as_an_error_and_carries_its_reason_in_the_list_and_the_detail()
    {
        var (service, db, _) = CreateService(nameof(A_refused_start_is_listed_as_an_error_and_carries_its_reason_in_the_list_and_the_detail));
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var refused = new WorkflowExecutionLog(Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, _clock.UtcNow);
        refused.EndRefused(WorkflowFailureReasons.DidNotCompile, _clock.UtcNow, "Version does not compile.");
        var succeeded = new WorkflowExecutionLog(Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _clock.UtcNow.AddSeconds(-1));
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(refused, succeeded);
        await db.SaveBothAsync();

        var errors = await service.GetExecutionsPagedAsync(userId, automation.Id, hasErrors: true);
        var all = await service.GetExecutionsAsync(userId, automation.Id);
        var detail = await service.GetExecutionAsync(userId, automation.Id, refused.Id);

        errors.Items.Should().ContainSingle().Which.Id.Should().Be(refused.Id);
        errors.TotalCount.Should().Be(1);
        all.Single(e => e.Id == refused.Id).FailureReason.Should().Be(WorkflowFailureReasons.DidNotCompile);
        all.Single(e => e.Id == succeeded.Id).FailureReason.Should().BeNull();
        detail.FailureReason.Should().Be(WorkflowFailureReasons.DidNotCompile);
    }

    [Fact]
    public async Task GetExecutionAsync_returns_execution_with_entries()
    {
        var (service, db, _) = CreateService(nameof(GetExecutionAsync_returns_execution_with_entries));
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var log = new WorkflowExecutionLog(Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _clock.UtcNow);
        var entry = new WorkflowExecutionLogEntry(Guid.NewGuid(), log.Id, "node1", "block1",
            LogEntryLevel.Info, "msg", null, null, null, _clock.UtcNow);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        db.WorkflowStore().WorkflowExecutionLogEntries.Add(entry);
        await db.SaveBothAsync();

        var result = await service.GetExecutionAsync(userId, automation.Id, log.Id);

        result.Id.Should().Be(log.Id);
        result.Entries.Should().ContainSingle(e => e.NodeId == "node1");
    }

    [Fact]
    public async Task The_detail_of_a_machine_run_carries_its_grant_its_attempts_and_the_calls_of_a_callee_step()
    {
        var granted = _clock.UtcNow.AddSeconds(1);
        var machineRuns = MachineRuns();
        var (service, db, _) = CreateService(
            nameof(The_detail_of_a_machine_run_carries_its_grant_its_attempts_and_the_calls_of_a_callee_step), machineRuns: machineRuns);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var log = new WorkflowExecutionLog(Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Succeeded, _clock.UtcNow);
        var calls = $$"""[{"node":"call","workflowId":"{{Guid.NewGuid()}}","versionId":"{{Guid.NewGuid()}}"}]""";
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        db.WorkflowStore().WorkflowExecutionLogEntries.Add(new WorkflowExecutionLogEntry(Guid.NewGuid(), log.Id, "inner", "block",
            LogEntryLevel.Info, "msg", null, null, calls, _clock.UtcNow, 2));
        db.WorkflowStore().WorkflowExecutionSteps.Add(new WorkflowExecutionStep(Guid.NewGuid(), log.Id, "inner", "block",
            _clock.UtcNow, _clock.UtcNow, 0, WorkflowExecutionStepStatus.Succeeded, 1, null, null, null, null, null, 2)
        {
            CallStackJson = calls,
        });
        await db.SaveBothAsync();
        machineRuns.ListAsync(
                Arg.Is<MachineRunQuery>(query => query.ExecutionIds != null && query.ExecutionIds.SequenceEqual(new[] { log.Id })),
                Arg.Any<CancellationToken>())
            .Returns(new MachineRunPage(
                [
                    new MachineRunRow(log.Id, workflow.Id, MachineRunState.Finished, null, MachineRunOutcome.Completed, 3, 0, 1,
                        userId, automation.Id, WorkflowStartKind.Trigger, WorkflowTraceMode.Full, true, _clock.UtcNow, granted, granted),
                ],
                false));

        var detail = await service.GetExecutionAsync(userId, automation.Id, log.Id);

        detail.GrantedAtUtc.Should().Be(granted);
        detail.Entries.Should().ContainSingle().Which.AttemptNumber.Should().Be(2);
        var step = detail.Steps.Should().ContainSingle().Subject;
        step.AttemptNumber.Should().Be(2);
        JsonNode.DeepEquals(JsonNode.Parse(step.CallStackJson!), JsonNode.Parse(calls)).Should().BeTrue();
    }

    private static IMachineRunStore MachineRuns()
    {
        var store = Substitute.For<IMachineRunStore>();
        store.ListAsync(Arg.Any<MachineRunQuery>(), Arg.Any<CancellationToken>()).Returns(new MachineRunPage([], false));
        return store;
    }

    [Fact]
    public async Task GetExecutionAsync_throws_when_execution_not_found()
    {
        var (service, db, _) = CreateService(nameof(GetExecutionAsync_throws_when_execution_not_found));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.GetExecutionAsync(userId, automation.Id, Guid.NewGuid());

        await action.Should().ThrowAsync<WorkflowExecutionNotFoundException>();
    }

    [Fact]
    public async Task CreateAutomationAsync_with_another_users_workflow_throws_not_found()
    {
        var (service, db, _) = CreateService(nameof(CreateAutomationAsync_with_another_users_workflow_throws_not_found));
        var ownerUserId = Guid.NewGuid();
        var callerUserId = Guid.NewGuid();
        db.SeedUser(ownerUserId);
        db.SeedUser(callerUserId);
        var foreignWorkflow = SeededWorkflow.New(Guid.NewGuid(), "Foreign WF", null, "{}", null, null, true, ownerUserId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(foreignWorkflow);

        var act = async () => await service.CreateAutomationAsync(callerUserId,
            new CreateAutomationRequest("Auto", null, foreignWorkflow.Id, null, System.Array.Empty<CreateAutomationTriggerRequest>()));

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
        db.Automations.Should().BeEmpty(because: "an automation must not bind to another user's workflow");
    }

    [Fact]
    public async Task UpdateAutomationAsync_rebinding_to_another_users_workflow_throws_not_found()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_rebinding_to_another_users_workflow_throws_not_found));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var otherUserId = Guid.NewGuid();
        db.SeedUser(otherUserId);
        var foreignWorkflow = SeededWorkflow.New(Guid.NewGuid(), "Foreign WF", null, "{}", null, null, true, otherUserId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(foreignWorkflow);

        var act = async () => await service.UpdateAutomationAsync(userId, automation.Id,
            new UpdateAutomationRequest("Auto", null, foreignWorkflow.Id, null));

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
    }

    [Fact]
    public async Task UpdateAutomationAsync_rebinding_to_own_new_workflow_succeeds()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_rebinding_to_own_new_workflow_succeeds));
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var newWorkflow = SeededWorkflow.New(Guid.NewGuid(), "New WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(newWorkflow);

        var result = await service.UpdateAutomationAsync(userId, automation.Id,
            new UpdateAutomationRequest("Auto Renamed", null, newWorkflow.Id, null));

        result.Should().NotBeNull();
        result.WorkflowId.Should().Be(newWorkflow.Id, because: "the rebind must persist and re-map without an NRE");
        result.WorkflowName.Should().Be("New WF");
    }

    [Fact]
    public async Task AddTriggerAsync_webhookId_taken_by_another_user_is_rejected()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_webhookId_taken_by_another_user_is_rejected), [factory]);

        var userA = Guid.NewGuid();
        var (_, autoA) = await SeedAutomationAsync(db, userA);
        var userB = Guid.NewGuid();
        db.SeedUser(userB);
        var workflowB = SeededWorkflow.New(Guid.NewGuid(), "WF-B", null, "{}", null, null, true, userB, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflowB);
        var autoB = new Automation(Guid.NewGuid(), "Auto-B", "Desc", workflowB.Id, null, true, false, userB, _clock.UtcNow, null);
        db.Automations.Add(autoB);
        await db.SaveChangesAsync();

        const string sharedConfig = """{"webhookId":"wh-shared"}""";
        var addA = await service.AddTriggerAsync(userA, autoA.Id, new CreateAutomationTriggerRequest("Webhook", sharedConfig));
        addA.Should().NotBeNull();

        var squat = async () => await service.AddTriggerAsync(userB, autoB.Id, new CreateAutomationTriggerRequest("Webhook", sharedConfig));
        await squat.Should().ThrowAsync<ArgumentException>();

        var triggerA = db.AutomationTriggers.Single(t => t.AutomationId == autoA.Id);
        var updateOwn = async () => await service.UpdateTriggerAsync(userA, autoA.Id, triggerA.Id,
            new UpdateAutomationTriggerRequest("Webhook", sharedConfig));
        await updateOwn.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_webhook_id_claimed_after_its_owner_let_it_go_does_not_inherit_the_previous_owners_invocations()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(A_webhook_id_claimed_after_its_owner_let_it_go_does_not_inherit_the_previous_owners_invocations), [factory]);

        var userA = Guid.NewGuid();
        var (_, autoA) = await SeedAutomationAsync(db, userA);
        var userB = Guid.NewGuid();
        db.SeedUser(userB);
        var workflowB = SeededWorkflow.New(Guid.NewGuid(), "WF-B", null, "{}", null, null, true, userB, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflowB);
        var autoB = new Automation(Guid.NewGuid(), "Auto-B", "Desc", workflowB.Id, null, true, false, userB, _clock.UtcNow, null);
        db.Automations.Add(autoB);
        await db.SaveChangesAsync();

        const string config = """{"webhookId":"wh-reused"}""";
        var addA = await service.AddTriggerAsync(userA, autoA.Id, new CreateAutomationTriggerRequest("Webhook", config));
        db.WebhookInvocations.Add(new WebhookInvocation(
            Guid.NewGuid(), userA, "wh-reused", _clock.UtcNow, """{"Authorization":"Bearer owner-a"}""", "{}", "198.51.100.1", 202, null));
        await db.SaveChangesAsync();

        await service.UpdateTriggerAsync(userA, autoA.Id, addA.Id, new UpdateAutomationTriggerRequest("Webhook", config));
        db.WebhookInvocations.Count(x => x.WebhookId == "wh-reused").Should().Be(1, "the owner re-saving its own trigger keeps its history");

        await service.DeleteTriggerAsync(userA, autoA.Id, addA.Id);
        await service.AddTriggerAsync(userB, autoB.Id, new CreateAutomationTriggerRequest("Webhook", config));

        db.ChangeTracker.Clear();
        db.WebhookInvocations.Count(x => x.WebhookId == "wh-reused").Should().Be(0,
            "the history, headers included, was the previous owner's and must not reach whoever claims the id next");
    }

    [Theory]
    [InlineData(" wh-padded")]
    [InlineData("wh-padded ")]
    [InlineData("\twh-padded\n")]
    public async Task AddTriggerAsync_refuses_a_webhook_id_with_surrounding_whitespace_and_accepts_the_trimmed_id(string paddedId)
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_refuses_a_webhook_id_with_surrounding_whitespace_and_accepts_the_trimmed_id) + paddedId.GetHashCode(), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var padded = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("Webhook", System.Text.Json.JsonSerializer.Serialize(new { webhookId = paddedId })));
        var trimmed = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("Webhook", System.Text.Json.JsonSerializer.Serialize(new { webhookId = paddedId.Trim() })));

        await padded.Should().ThrowAsync<ArgumentException>().WithMessage("*whitespace*");
        await trimmed.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("@@@@")]
    [InlineData("99 99 99 99 99")]
    [InlineData("not a cron")]
    public async Task AddTriggerAsync_invalid_cron_expression_is_rejected(string cron)
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Cron");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("cronExpression", "Cron", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_invalid_cron_expression_is_rejected) + cron.GetHashCode(), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var act = async () => await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("Cron", System.Text.Json.JsonSerializer.Serialize(new { cronExpression = cron })));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty(because: "an invalid cron expression must not be persisted as a dead trigger");
    }

    [Fact]
    public async Task AddTriggerAsync_valid_cron_expression_is_accepted()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Cron");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("cronExpression", "Cron", PluginConfigFieldType.Text, true, false, null, null),
        });
        var (service, db, _) = CreateService(nameof(AddTriggerAsync_valid_cron_expression_is_accepted), [factory]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);

        var result = await service.AddTriggerAsync(userId, automation.Id,
            new CreateAutomationTriggerRequest("Cron", System.Text.Json.JsonSerializer.Serialize(new { cronExpression = "0 7 * * *" })));

        result.Should().NotBeNull();
    }

    private static ITriggerPluginFactory WebhookFactory()
    {
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("Webhook");
        factory.DisplayName.Returns("Webhook Trigger");
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, null),
        });
        return factory;
    }

    [Fact]
    public async Task GetAutomationAsync_masks_webhook_trigger_secret()
    {
        var (service, db, _) = CreateService(nameof(GetAutomationAsync_masks_webhook_trigger_secret), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "Webhook",
            """{"webhookId":"wh-1","secret":"s3cr3t"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var response = await service.GetAutomationAsync(userId, automation.Id);

        var config = System.Text.Json.JsonElement.Parse(response.Triggers.Single().ConfigurationJson);
        config.GetProperty("secret").GetString().Should().Be("***");
        config.GetProperty("webhookId").GetString().Should().Be("wh-1");
    }

    [Fact]
    public async Task CreateAutomationAsync_stores_the_webhook_secret_encrypted_and_answers_it_masked()
    {
        var (service, db, registry) = CreateService(nameof(CreateAutomationAsync_stores_the_webhook_secret_encrypted_and_answers_it_masked), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);

        var created = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflow.Id, null, new[]
        {
            new CreateAutomationTriggerRequest("Webhook", """{"webhookId":"wh-enc","secret":"plain-hook-secret"}"""),
        }));

        var stored = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.AutomationId == created.Id);
        stored.ConfigurationJson.Should().NotContain("plain-hook-secret");
        TestTriggerConfigProtector.For(registry).Unprotect("Webhook", stored.ConfigurationJson).Should().Contain("plain-hook-secret");
        created.Triggers.Single().ConfigurationJson.Should().NotContain("plain-hook-secret").And.Contain("***");
    }

    [Fact]
    public async Task UpdateTriggerAsync_preserves_secret_when_masked_sentinel_resubmitted()
    {
        var (service, db, registry) = CreateService(nameof(UpdateTriggerAsync_preserves_secret_when_masked_sentinel_resubmitted), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "Webhook",
            """{"webhookId":"wh-1","secret":"s3cr3t"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateTriggerAsync(userId, automation.Id, triggerId,
            new UpdateAutomationTriggerRequest("Webhook", """{"webhookId":"wh-1","secret":"***"}"""));

        var stored = await db.AutomationTriggers.AsNoTracking().FirstAsync(t => t.Id == triggerId);
        System.Text.Json.JsonElement.Parse(TestTriggerConfigProtector.For(registry).Unprotect("Webhook", stored.ConfigurationJson))
            .GetProperty("secret").GetString().Should().Be("s3cr3t");
    }

    [Fact]
    public async Task UpdateTriggerAsync_persists_a_changed_secret()
    {
        var (service, db, registry) = CreateService(nameof(UpdateTriggerAsync_persists_a_changed_secret), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "Webhook",
            """{"webhookId":"wh-1","secret":"s3cr3t"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateTriggerAsync(userId, automation.Id, triggerId,
            new UpdateAutomationTriggerRequest("Webhook", """{"webhookId":"wh-1","secret":"rotated"}"""));

        var stored = await db.AutomationTriggers.AsNoTracking().FirstAsync(t => t.Id == triggerId);
        stored.ConfigurationJson.Should().NotContain("rotated", "the secret is stored encrypted");
        System.Text.Json.JsonElement.Parse(TestTriggerConfigProtector.For(registry).Unprotect("Webhook", stored.ConfigurationJson))
            .GetProperty("secret").GetString().Should().Be("rotated");
    }

    [Fact]
    public async Task UpdateTriggerAsync_preserves_ciphertext_when_an_unrelated_field_changes()
    {
        var (service, db, registry) = CreateService(nameof(UpdateTriggerAsync_preserves_ciphertext_when_an_unrelated_field_changes), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        var protector = TestTriggerConfigProtector.For(registry);
        var original = protector.ProtectNew("Webhook", """{"webhookId":"wh-1","secret":"already-protected"}""");
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "Webhook", original, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateTriggerAsync(userId, automation.Id, triggerId,
            new UpdateAutomationTriggerRequest("Webhook", """{"webhookId":"wh-renamed","secret":"***"}"""));

        var saved = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        saved.ConfigurationJson.Should().Contain("wh-renamed");
        System.Text.Json.JsonElement.Parse(saved.ConfigurationJson).GetProperty("secret").GetString()
            .Should().Be(System.Text.Json.JsonElement.Parse(original).GetProperty("secret").GetString());
        protector.Unprotect("Webhook", saved.ConfigurationJson).Should().Contain("already-protected");
    }

    [Fact]
    public async Task UpdateTriggerAsync_refuses_an_edit_that_would_keep_an_unreadable_stored_secret_and_leaves_the_row_alone()
    {
        var (service, db, registry) = CreateService(nameof(UpdateTriggerAsync_refuses_an_edit_that_would_keep_an_unreadable_stored_secret_and_leaves_the_row_alone), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        var lostKeyRing = new TriggerConfigProtector(
            new EphemeralDataProtectionProvider(), registry, NullLogger<TriggerConfigProtector>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var stored = lostKeyRing.ProtectNew("Webhook", """{"webhookId":"wh-1","secret":"written-under-a-lost-key"}""");
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "Webhook", stored, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var edit = async () => await service.UpdateTriggerAsync(userId, automation.Id, triggerId,
            new UpdateAutomationTriggerRequest("Webhook", """{"webhookId":"wh-renamed","secret":"***"}"""));

        (await edit.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("Re-enter the secret");
        var after = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        var before = System.Text.Json.JsonElement.Parse(stored);
        var now = System.Text.Json.JsonElement.Parse(after.ConfigurationJson);
        now.GetProperty("webhookId").GetString().Should().Be("wh-1");
        now.GetProperty("secret").GetString().Should().Be(before.GetProperty("secret").GetString());
    }

    private const string WebhookSecretReference = "ref:home:reeve/hooks#front-door";

    [Fact]
    public async Task CreateAutomationAsync_refuses_a_secret_reference_in_a_sensitive_trigger_field_without_echoing_it()
    {
        var (service, db, _) = CreateService(nameof(CreateAutomationAsync_refuses_a_secret_reference_in_a_sensitive_trigger_field_without_echoing_it), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);

        var create = async () => await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflow.Id, null, new[]
        {
            new CreateAutomationTriggerRequest("Webhook", $$"""{"webhookId":"wh-ref","secret":"{{WebhookSecretReference}}"}"""),
        }));

        (await create.Should().ThrowAsync<ArgumentException>()).And.Message
            .Should().Contain("secret").And.NotContain(WebhookSecretReference);
        db.Automations.AsNoTracking().Where(a => a.CreatedByUserId == userId).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateTriggerAsync_refuses_a_secret_reference_in_a_sensitive_field_and_leaves_the_row_alone()
    {
        var (service, db, registry) = CreateService(nameof(UpdateTriggerAsync_refuses_a_secret_reference_in_a_sensitive_field_and_leaves_the_row_alone), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (_, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        var original = TestTriggerConfigProtector.For(registry).ProtectNew("Webhook", """{"webhookId":"wh-1","secret":"typed-secret"}""");
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "Webhook", original, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var edit = async () => await service.UpdateTriggerAsync(userId, automation.Id, triggerId,
            new UpdateAutomationTriggerRequest("Webhook", $$"""{"webhookId":"wh-1","secret":"{{WebhookSecretReference}}"}"""));

        (await edit.Should().ThrowAsync<ArgumentException>()).And.Message.Should().NotContain(WebhookSecretReference);
        var after = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        var now = System.Text.Json.JsonElement.Parse(after.ConfigurationJson);
        now.GetProperty("secret").GetString().Should().Be(System.Text.Json.JsonElement.Parse(original).GetProperty("secret").GetString());
        now.GetProperty("webhookId").GetString().Should().Be("wh-1");
    }

    [Fact]
    public async Task UpdateAutomationAsync_refuses_a_secret_reference_in_a_sensitive_trigger_field()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_refuses_a_secret_reference_in_a_sensitive_trigger_field), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(null, "Webhook", $$"""{"webhookId":"wh-1","secret":"{{WebhookSecretReference}}"}""")));

        (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().NotContain(WebhookSecretReference);
        db.AutomationTriggers.AsNoTracking().Where(t => t.AutomationId == automation.Id).Should().BeEmpty();
    }

    private static string StateChangeConfig(Guid deviceId) =>
        $$"""{"toValue":"on","deviceId":"{{deviceId}}","canonicalCapabilityKey":"sensor.motionDetected"}""";

    private static UpdateAutomationRequest UpdateWith(
        Automation automation,
        Guid workflowId,
        params UpdateAutomationTriggerItem[] triggers) =>
        new(automation.Name, automation.Description, workflowId, null, null, triggers);

    [Fact]
    public async Task UpdateAutomationAsync_repoints_a_trigger_left_on_a_deleted_device()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_repoints_a_trigger_left_on_a_deleted_device), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "StateChange", StateChangeConfig(Guid.NewGuid()), true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var survivingDeviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);

        await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(triggerId, "StateChange", StateChangeConfig(survivingDeviceId))));

        var stored = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        System.Text.Json.JsonElement.Parse(stored.ConfigurationJson)
            .GetProperty("deviceId").GetString().Should().Be(survivingDeviceId.ToString());
    }

    [Fact]
    public async Task UpdateAutomationAsync_leaves_triggers_untouched_when_the_payload_omits_them()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_leaves_triggers_untouched_when_the_payload_omits_them), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "StateChange", StateChangeConfig(deviceId), true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateAutomationAsync(userId, automation.Id,
            new UpdateAutomationRequest("Renamed", automation.Description, workflow.Id, null));

        db.AutomationTriggers.AsNoTracking().Where(t => t.AutomationId == automation.Id).Should().ContainSingle();
    }

    [Fact]
    public async Task UpdateAutomationAsync_adds_an_id_less_trigger_and_deletes_the_omitted_ones()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_adds_an_id_less_trigger_and_deletes_the_omitted_ones), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        var droppedId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            droppedId, automation.Id, "StateChange", StateChangeConfig(deviceId), true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(null, "StateChange", StateChangeConfig(deviceId))));

        var stored = await db.AutomationTriggers.AsNoTracking().Where(t => t.AutomationId == automation.Id).ToListAsync();
        stored.Should().ContainSingle().Which.Id.Should().NotBe(droppedId);
    }

    [Fact]
    public async Task UpdateAutomationAsync_rejects_a_trigger_id_belonging_to_another_automation()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_rejects_a_trigger_id_belonging_to_another_automation), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var other = new Automation(Guid.NewGuid(), "Other", null, workflow.Id, null, true, false, userId, _clock.UtcNow, null);
        db.Automations.Add(other);
        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        var foreignTriggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            foreignTriggerId, other.Id, "StateChange", StateChangeConfig(deviceId), true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var action = async () => await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(foreignTriggerId, "StateChange", StateChangeConfig(deviceId))));

        await action.Should().ThrowAsync<AutomationTriggerNotFoundException>();
        var untouched = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == foreignTriggerId);
        untouched.AutomationId.Should().Be(other.Id);
    }

    [Fact]
    public async Task UpdateAutomationAsync_does_not_persist_the_rename_when_a_trigger_is_invalid()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_does_not_persist_the_rename_when_a_trigger_is_invalid), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.UpdateAutomationAsync(userId, automation.Id,
            new UpdateAutomationRequest("Renamed", automation.Description, workflow.Id, null, null,
                [new UpdateAutomationTriggerItem(null, "StateChange", """{"toValue":"on"}""")]));

        await action.Should().ThrowAsync<ArgumentException>();
        var stored = await db.Automations.AsNoTracking().SingleAsync(a => a.Id == automation.Id);
        stored.Name.Should().Be("Auto");
        db.AutomationTriggers.AsNoTracking().Where(t => t.AutomationId == automation.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAutomationAsync_preserves_a_masked_secret_on_a_trigger_matched_by_id()
    {
        var (service, db, registry) = CreateService(nameof(UpdateAutomationAsync_preserves_a_masked_secret_on_a_trigger_matched_by_id), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "Webhook", """{"webhookId":"wh-1","secret":"s3cr3t"}""", true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(triggerId, "Webhook", """{"webhookId":"wh-2","secret":"***"}""")));

        var stored = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        var config = System.Text.Json.JsonElement.Parse(TestTriggerConfigProtector.For(registry).Unprotect("Webhook", stored.ConfigurationJson));
        config.GetProperty("secret").GetString().Should().Be("s3cr3t");
        config.GetProperty("webhookId").GetString().Should().Be("wh-2");
    }

    [Fact]
    public async Task UpdateAutomationAsync_preserves_ciphertext_when_an_unrelated_field_changes()
    {
        var (service, db, registry) = CreateService(nameof(UpdateAutomationAsync_preserves_ciphertext_when_an_unrelated_field_changes), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var triggerId = Guid.NewGuid();
        var protector = TestTriggerConfigProtector.For(registry);
        var original = protector.ProtectNew("Webhook", """{"webhookId":"wh-1","secret":"already-protected"}""");
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id, "Webhook", original, true, _clock.UtcNow));
        await db.SaveChangesAsync();

        await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(triggerId, "Webhook", """{"webhookId":"wh-renamed","secret":"***"}""")));

        var saved = await db.AutomationTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId);
        saved.ConfigurationJson.Should().Contain("wh-renamed");
        System.Text.Json.JsonElement.Parse(saved.ConfigurationJson).GetProperty("secret").GetString()
            .Should().Be(System.Text.Json.JsonElement.Parse(original).GetProperty("secret").GetString());
        protector.Unprotect("Webhook", saved.ConfigurationJson).Should().Contain("already-protected");
    }

    [Fact]
    public async Task UpdateAutomationAsync_rejects_a_masked_secret_on_an_id_less_trigger()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_rejects_a_masked_secret_on_an_id_less_trigger), [WebhookFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);

        var action = async () => await service.UpdateAutomationAsync(userId, automation.Id, UpdateWith(automation, workflow.Id,
            new UpdateAutomationTriggerItem(null, "Webhook", """{"webhookId":"wh-1","secret":"***"}""")));

        (await action.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("secret");
        db.AutomationTriggers.AsNoTracking().Where(t => t.AutomationId == automation.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAutomationAsync_rejects_the_same_trigger_listed_twice()
    {
        var (service, db, _) = CreateService(nameof(UpdateAutomationAsync_rejects_the_same_trigger_listed_twice), [StateChangeFactory()]);
        var userId = Guid.NewGuid();
        var (workflow, automation) = await SeedAutomationAsync(db, userId);
        var deviceId = SeedCanonicalDevice(db, "Sensor", typedState: null);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "StateChange", StateChangeConfig(deviceId), true, _clock.UtcNow));
        await db.SaveChangesAsync();

        var item = new UpdateAutomationTriggerItem(triggerId, "StateChange", StateChangeConfig(deviceId));
        var action = async () => await service.UpdateAutomationAsync(userId, automation.Id,
            UpdateWith(automation, workflow.Id, item, item));

        await action.Should().ThrowAsync<ArgumentException>();
    }
}

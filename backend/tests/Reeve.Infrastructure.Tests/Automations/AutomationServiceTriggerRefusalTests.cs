using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Observability;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationServiceTriggerRefusalTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid automationId = Guid.NewGuid();

    public ValueTask DisposeAsync() => db.DisposeAsync();

    private AutomationService Service()
    {
        var protector = new TriggerConfigProtector(
            new EphemeralDataProtectionProvider(), NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
        var conditions = new TriggerStateConditionRegistry([new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>())]);
        return new AutomationService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), new TestClock(Now), protector, conditions,
            Substitute.For<IObjectFindings>(), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
    }

    private async Task SeedAutomationAsync()
    {
        db.Users.Add(new User(userId, "owner", "Owner", null, UserStatus.Active, false));
        db.Automations.Add(new Automation(automationId, "Auto", null, Guid.NewGuid(), null, true, false, userId, Now));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_edit_that_extends_the_masked_webhook_secret_is_refused_and_keeps_the_trigger()
    {
        await SeedAutomationAsync();
        const string before = """{"webhookId":"door","secret":"first"}""";
        var trigger = new AutomationTrigger(Guid.NewGuid(), automationId, "Webhook", before, true, Now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var act = () => Service().UpdateTriggerAsync(userId, automationId, trigger.Id,
            new UpdateAutomationTriggerRequest("Webhook", """{"webhookId":"door","secret":"***second"}"""));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'secret'*");
        (await db.AutomationTriggers.AsNoTracking().SingleAsync()).ConfigurationJson.Should().Be(before);
    }

    private async Task<Guid> SeedDeviceAsync(string deviceType, CanonicalDevice? typedState, CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var source = new DeviceSource(instanceId, $"0x{deviceId:N}", deviceType, null, Now);
        var device = new LogicalDevice(deviceId, deviceType, "Device", null, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.ActiveSourceId!.Value, null, Now, Now,
            typedStateJson: typedState is null ? null : JsonSerializer.SerializeToDocument(typedState, typedState.GetType(), StateOptions),
            capabilityDescriptorJson: descriptor is null
                ? null
                : JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return deviceId;
    }

    private async Task AssertRefusedAsync(string triggerTypeId, string configurationJson)
    {
        await SeedAutomationAsync();

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(triggerTypeId, configurationJson));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public Task A_state_change_trigger_naming_neither_a_device_nor_a_helper_is_refused() =>
        AssertRefusedAsync("StateChange", """{"toValue":"on"}""");

    [Fact]
    public async Task A_state_change_trigger_naming_both_an_existing_device_and_a_helper_is_refused()
    {
        var light = new LightDevice(Guid.NewGuid(), "0x00124b0022aa55cc", "Light", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, IsOn: false);
        var deviceId = await SeedDeviceAsync(DeviceTypes.Light, light);

        await AssertRefusedAsync("StateChange", $$"""{"toValue":"on","deviceId":"{{deviceId}}","helperId":"{{Guid.NewGuid()}}","canonicalCapabilityKey":"light.isOn"}""");
    }

    [Fact]
    public async Task A_state_change_trigger_on_an_existing_device_without_a_capability_key_is_refused()
    {
        var light = new LightDevice(Guid.NewGuid(), "0x00124b0022aa55cc", "Light", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, IsOn: false);
        var deviceId = await SeedDeviceAsync(DeviceTypes.Light, light);

        await AssertRefusedAsync("StateChange", $$"""{"toValue":"on","deviceId":"{{deviceId}}"}""");
    }

    [Fact]
    public Task A_state_change_trigger_on_a_device_that_does_not_exist_is_refused() =>
        AssertRefusedAsync("StateChange", $$"""{"toValue":"on","deviceId":"{{Guid.NewGuid()}}","canonicalCapabilityKey":"light.isOn"}""");

    [Fact]
    public Task A_cron_trigger_with_an_unparseable_expression_is_refused() =>
        AssertRefusedAsync("Cron", """{"cronExpression":"not a cron"}""");

    [Fact]
    public async Task A_state_change_trigger_on_a_write_only_command_is_refused()
    {
        var chime = new ChimeDevice(Guid.NewGuid(), "0x00124b0022aa55ee", "Chime", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, Enabled: true);
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.Chime, chime);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"chime.command"}"""));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_change_trigger_on_an_appliance_command_is_refused()
    {
        var washer = new ApplianceDevice(Guid.NewGuid(), "0x00124b0022aa55ef", "Washer", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, OperationalState: "running");
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.Appliance, washer);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"start","deviceId":"{{deviceId}}","canonicalCapabilityKey":"appliance.command"}"""));

        (await act.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("appliance.command");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_change_trigger_on_an_air_purifier_command_is_refused()
    {
        var purifier = new AirPurifierDevice(Guid.NewGuid(), "0x00124b0022aa55f0", "Purifier", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, IsOn: true);
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.AirPurifier, purifier);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"reset_hepa_filter","deviceId":"{{deviceId}}","canonicalCapabilityKey":"airpurifier.command"}"""));

        (await act.Should().ThrowAsync<ArgumentException>()).And.Message.Should().Contain("airpurifier.command");
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_change_trigger_on_a_key_the_device_never_reports_is_refused()
    {
        var light = new LightDevice(Guid.NewGuid(), "0x00124b0022aa55cc", "Light", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch, IsOn: false);
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.Light, light);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"light.noSuchProperty"}"""));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_change_trigger_on_a_channel_the_device_does_not_declare_is_refused()
    {
        var twoGang = new SwitchDevice(Guid.NewGuid(), "0x00124b0022aa55bb", "Switch", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
            Channels: [new SwitchChannel(0, IsOn: false, Label: "Left"), new SwitchChannel(1, IsOn: false, Label: "Right")]);
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
            }]);
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.Switch, twoGang, descriptor);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"true","deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[9].isOn"}"""));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("outlet.channels[0].power")]
    [InlineData("outlet.channels[0].brightness")]
    public async Task A_state_change_trigger_on_a_channel_member_the_channel_does_not_declare_is_refused(string key)
    {
        var plug = new OutletDevice(Guid.NewGuid(), "0x00124b0022aa5601", "Plug", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
            [new OutletChannel(0, true) { Brightness = 40 }]);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "plug", "Plug") { Members = [new("isOn", true)] }],
            }]);
        await SeedAutomationAsync();
        var deviceId = await SeedDeviceAsync(DeviceTypes.Outlet, plug, descriptor);

        var act = () => Service().AddTriggerAsync(userId, automationId, new CreateAutomationTriggerRequest(
            "StateChange", $$"""{"toValue":"40","deviceId":"{{deviceId}}","canonicalCapabilityKey":"{{key}}"}"""));

        await act.Should().ThrowAsync<ArgumentException>();
        db.AutomationTriggers.Should().BeEmpty();
    }
}

using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceServiceCommandTargetCodeTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 9, 12, 0, 0, TimeSpan.Zero);

    private const string Missing = "device.capability.missing";
    private const string ChannelMissing = "device.channel.missing";
    private const string Unsupported = "device.target.unsupported-by-source";
    private const string ReadOnly = "device.capability.controllability-lost";
    private const string OutOfDomain = "device.capability.value-domain-changed";

    private static CapabilityAvailability IsOn(bool controllable = true) =>
        new("light.isOn", CapabilityKind.Toggle, controllable, "On");

    private static CapabilityAvailability Brightness(double? max = 100) =>
        new("light.brightness", CapabilityKind.Number, true, "Brightness", Unit: "percent", Min: 0, Max: max);

    private static CapabilityAvailability Channels(params (int Number, bool Controllable)[] channels) =>
        new("light.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = channels.Select(item => new ChannelDeclaration(item.Number, $"s{item.Number}", $"Ch {item.Number}", item.Controllable)).ToArray(),
        };

    private static async Task<Guid> SeedAsync(string database, DeviceType type, params CapabilityAvailability[]?[] descriptorsBySource)
    {
        using var seed = TestDbContextFactory.Create(database);
        var deviceId = Guid.NewGuid();
        LogicalDevice? device = null;
        var sources = new List<DeviceSource>();
        for (var index = 0; index < descriptorsBySource.Length; index++)
        {
            var instanceId = Guid.NewGuid();
            seed.SeedPluginInstance(instanceId);
            var source = new DeviceSource(instanceId, $"ext-{index}", type.ToString(), null, Now);
            sources.Add(source);
            if (device is null) device = new LogicalDevice(deviceId, type.ToString(), "Device", roomId: null, source, Now);
            else device.AttachSource(source, Now);
        }

        seed.LogicalDevices.Add(device!);
        for (var index = 0; index < sources.Count; index++)
        {
            if (descriptorsBySource[index] is not { } capabilities) continue;
            var descriptor = new CapabilityAvailabilityDescriptor(type, capabilities);
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(
                sources[index].Id, null, Now, Now, typedStateJson: null,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        }

        await seed.SaveChangesAsync();
        return deviceId;
    }

    private static async Task<InvalidDeviceCommandException> RefusedAsync(
        string database, Guid deviceId, DeviceType type, params DeviceCommandValue[] values)
    {
        using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        var plugin = Substitute.For<IInputPlugin>();
        plugin.SupportsTypedCommands.Returns(true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(Arg.Any<Guid>()).Returns(plugin);
        manager.GetPluginTypeId(Arg.Any<Guid>()).Returns("test.plugin");
        var clock = new TestClock(Now);
        var authorizationService = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(db, clock, manager, Substitute.For<IDeviceRealtimeNotifier>(), TestDomainMetrics.Create(),
            TestCommandLogs.For(db), authorizationService: authorizationService, currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(db, authorizationService, accessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(db));

        var act = async () => await service.SendCanonicalCommandBypassingAccessAsync(
            Guid.NewGuid(), deviceId, new CanonicalDeviceCommandRequest(type, values));
        return (await act.Should().ThrowAsync<InvalidDeviceCommandException>()).Which;
    }

    private static async Task<string?> CodeAsync(
        string database, DeviceType type, CapabilityAvailability[]?[] descriptorsBySource, params DeviceCommandValue[] values)
    {
        var deviceId = await SeedAsync(database, type, descriptorsBySource);
        return (await RefusedAsync(database, deviceId, type, values)).Code;
    }

    [Fact]
    public async Task A_capability_no_source_declares_is_refused_as_missing()
    {
        var code = await CodeAsync(nameof(A_capability_no_source_declares_is_refused_as_missing), DeviceType.Light,
            [[IsOn()], [IsOn()]], DeviceCommandValue.Number("light.brightness", 50));

        code.Should().Be(Missing);
    }

    [Fact]
    public async Task A_capability_only_a_secondary_source_declares_is_refused_as_unsupported_by_the_active_source()
    {
        var code = await CodeAsync(nameof(A_capability_only_a_secondary_source_declares_is_refused_as_unsupported_by_the_active_source),
            DeviceType.Light, [[IsOn()], [IsOn(), Brightness()]], DeviceCommandValue.Number("light.brightness", 50));

        code.Should().Be(Unsupported);
    }

    [Fact]
    public async Task A_write_to_a_capability_read_only_on_every_source_is_refused_as_controllability_lost()
    {
        var code = await CodeAsync(nameof(A_write_to_a_capability_read_only_on_every_source_is_refused_as_controllability_lost),
            DeviceType.Light, [[IsOn(controllable: false)], [IsOn(controllable: false)]], DeviceCommandValue.Toggle("light.isOn", true));

        code.Should().Be(ReadOnly);
    }

    [Fact]
    public async Task A_target_read_only_on_the_active_source_but_controllable_on_another_is_unsupported_by_the_active_source()
    {
        var code = await CodeAsync(nameof(A_target_read_only_on_the_active_source_but_controllable_on_another_is_unsupported_by_the_active_source),
            DeviceType.Light, [[IsOn(controllable: false)], [IsOn()]], DeviceCommandValue.Toggle("light.isOn", true));

        code.Should().Be(Unsupported);
    }

    [Fact]
    public async Task A_value_above_the_maximum_is_refused_as_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_value_above_the_maximum_is_refused_as_value_domain_changed),
            DeviceType.Light, [[IsOn(), Brightness()]], DeviceCommandValue.Number("light.brightness", 500));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_value_below_the_minimum_is_refused_as_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_value_below_the_minimum_is_refused_as_value_domain_changed),
            DeviceType.Light, [[IsOn(), Brightness()]], DeviceCommandValue.Number("light.brightness", -5));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_value_outside_the_active_sources_range_that_another_source_accepts_is_unsupported_by_the_active_source()
    {
        var code = await CodeAsync(nameof(A_value_outside_the_active_sources_range_that_another_source_accepts_is_unsupported_by_the_active_source),
            DeviceType.Light, [[Brightness(max: 10)], [Brightness(max: 100)]], DeviceCommandValue.Number("light.brightness", 50));

        code.Should().Be(Unsupported);
    }

    [Fact]
    public async Task A_value_outside_every_sources_range_is_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_value_outside_every_sources_range_is_value_domain_changed),
            DeviceType.Light, [[Brightness(max: 10)], [Brightness(max: 20)]], DeviceCommandValue.Number("light.brightness", 50));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_token_the_catalog_does_not_allow_is_refused_as_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_token_the_catalog_does_not_allow_is_refused_as_value_domain_changed), DeviceType.Lock,
            [[new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "State")]],
            DeviceCommandValue.Enum("lock.lockState", "ajar-ish"));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_token_the_instance_narrowed_away_is_refused_as_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_token_the_instance_narrowed_away_is_refused_as_value_domain_changed), DeviceType.Lock,
            [[new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "State", AllowedTokens: ["locked", "unlocked"])]],
            DeviceCommandValue.Enum("lock.lockState", "jammed"));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_token_set_member_the_instance_does_not_offer_is_refused_as_value_domain_changed()
    {
        var code = await CodeAsync(nameof(A_token_set_member_the_instance_does_not_offer_is_refused_as_value_domain_changed), DeviceType.Vacuum,
            [[new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, true, "Areas", AllowedTokens: ["Kitchen"])]],
            DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["Kitchen", "Hall"]));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task A_channel_list_no_source_declares_is_refused_as_a_missing_channel()
    {
        var code = await CodeAsync(nameof(A_channel_list_no_source_declares_is_refused_as_a_missing_channel),
            DeviceType.Light, [[IsOn()]], DeviceCommandValue.Toggle("light.channels[3].isOn", true));

        code.Should().Be(ChannelMissing);
    }

    [Fact]
    public async Task A_channel_number_the_declared_list_lacks_is_refused_as_a_missing_channel()
    {
        var code = await CodeAsync(nameof(A_channel_number_the_declared_list_lacks_is_refused_as_a_missing_channel),
            DeviceType.Light, [[Channels((0, true), (1, true))]], DeviceCommandValue.Toggle("light.channels[5].isOn", true));

        code.Should().Be(ChannelMissing);
    }

    [Fact]
    public async Task A_channel_only_a_secondary_source_declares_is_unsupported_by_the_active_source()
    {
        var code = await CodeAsync(nameof(A_channel_only_a_secondary_source_declares_is_unsupported_by_the_active_source),
            DeviceType.Light, [[Channels((0, true))], [Channels((0, true), (1, true))]], DeviceCommandValue.Toggle("light.channels[1].isOn", true));

        code.Should().Be(Unsupported);
    }

    [Fact]
    public async Task A_write_to_a_read_only_channel_is_refused_as_controllability_lost()
    {
        var code = await CodeAsync(nameof(A_write_to_a_read_only_channel_is_refused_as_controllability_lost),
            DeviceType.Light, [[Channels((0, true), (1, false))]], DeviceCommandValue.Toggle("light.channels[1].isOn", true));

        code.Should().Be(ReadOnly);
    }

    [Fact]
    public async Task A_source_with_no_descriptor_refuses_with_the_code_of_the_first_assignment()
    {
        var code = await CodeAsync(nameof(A_source_with_no_descriptor_refuses_with_the_code_of_the_first_assignment),
            DeviceType.Light, [null], DeviceCommandValue.Toggle("light.isOn", true));

        code.Should().Be(Missing);
    }

    [Fact]
    public async Task A_target_only_another_source_describes_is_unsupported_when_the_active_source_has_no_descriptor()
    {
        var code = await CodeAsync(nameof(A_target_only_another_source_describes_is_unsupported_when_the_active_source_has_no_descriptor),
            DeviceType.Light, [null, [IsOn()]], DeviceCommandValue.Toggle("light.isOn", true));

        code.Should().Be(Unsupported);
    }

    [Fact]
    public async Task A_value_no_source_accepts_is_value_domain_changed_even_when_the_active_source_has_no_descriptor()
    {
        var code = await CodeAsync(nameof(A_value_no_source_accepts_is_value_domain_changed_even_when_the_active_source_has_no_descriptor),
            DeviceType.Light, [null, [Brightness(max: 10)]], DeviceCommandValue.Number("light.brightness", 50));

        code.Should().Be(OutOfDomain);
    }

    [Fact]
    public async Task An_assignment_without_a_key_on_a_source_with_no_descriptor_is_still_a_plain_refusal()
    {
        var code = await CodeAsync(nameof(An_assignment_without_a_key_on_a_source_with_no_descriptor_is_still_a_plain_refusal),
            DeviceType.Light, [null], new DeviceCommandValue(null!, CapabilityKind.Toggle, BoolValue: true));

        code.Should().BeNull();
    }

    [Fact]
    public async Task A_request_is_refused_with_the_code_of_its_first_failing_assignment()
    {
        var database = nameof(A_request_is_refused_with_the_code_of_its_first_failing_assignment);
        var deviceId = await SeedAsync(database, DeviceType.Light, [IsOn(), Brightness()]);
        var tooBright = DeviceCommandValue.Number("light.brightness", 500);
        var undeclared = DeviceCommandValue.Number("light.colorTemperature", 3000);

        (await RefusedAsync(database, deviceId, DeviceType.Light, tooBright, undeclared)).Code.Should().Be(OutOfDomain);
        (await RefusedAsync(database, deviceId, DeviceType.Light, undeclared, tooBright)).Code.Should().Be(Missing);
    }

    [Fact]
    public async Task A_well_formed_request_refused_for_its_shape_rather_than_its_target_carries_no_code()
    {
        var code = await CodeAsync(nameof(A_well_formed_request_refused_for_its_shape_rather_than_its_target_carries_no_code),
            DeviceType.Light, [[IsOn(), Brightness()]], DeviceCommandValue.Toggle("light.brightness", true));

        code.Should().BeNull();
    }
}

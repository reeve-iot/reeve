using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class GetPropertyBlockTests
{
    private readonly Guid deviceId = Guid.NewGuid();

    private Task<IReadOnlyDictionary<string, object?>> Run(
        ReeveDbContext db, string key, IReadOnlyDictionary<string, ClosedPortType>? types = null) =>
        new GetPropertyBlock().ExecuteAsync(Target(deviceId, key), Context(db, types: types), CancellationToken.None);

    private CanonicalContracts.LightDevice Light(bool isOn = true, int? brightness = null, string? effect = null) =>
        new(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: isOn, Brightness: brightness, Effect: effect);

    public static TheoryData<string, object> LightValues() => new()
    {
        { "light.isOn", true },
        { "light.brightness", 75d },
        { "light.effect", "rainbow" },
    };

    [Theory]
    [MemberData(nameof(LightValues))]
    public async Task It_reads_a_toggle_a_number_and_an_open_enum_as_their_terms_CLR_types(string key, object expected)
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(brightness: 75, effect: "rainbow"));

        var result = await Run(db, key);

        result["Value"].Should().Be(expected);
        result["Value"]!.GetType().Should().Be(expected.GetType());
    }

    [Fact]
    public async Task It_answers_a_device_the_workflow_owner_may_not_view_as_not_found()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());
        var context = Context(db, hiddenFromOwner: [deviceId]);

        var act = () => new GetPropertyBlock().ExecuteAsync(Target(deviceId, "light.isOn"), context, CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
        await ((IAuthorizationService)context.Services.GetService(typeof(IAuthorizationService))!).Received()
            .GetEffectiveDeviceAccessAsync(context.UserId, deviceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task It_reads_an_enum_and_a_text_as_strings()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, new CanonicalContracts.LockDevice(
            deviceId, "ext-lock", "Front door", Online: true, LastUpdateUtc: Now, LockState: "locked", ChangedBy: "keypad"));

        (await Run(db, "lock.lockState"))["Value"].Should().Be("locked");
        (await Run(db, "lock.changedBy"))["Value"].Should().Be("keypad");
    }

    [Fact]
    public async Task It_reads_a_token_set_as_a_list_the_compiled_collection_type_admits()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, new CanonicalContracts.VacuumDevice(deviceId, "ext-vac", "Robot", Online: true, LastUpdateUtc: Now)
        {
            SelectedAreas = ["Kitchen", "Hall"],
        });
        var types = TypesOf(new GetPropertyBlockFactory(), "Collection<String>");

        var value = (await Run(db, "vacuum.selectedAreas", types))["Value"];

        value.Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("Kitchen", "Hall");
        types["Value"].ClrType.IsInstanceOfType(value).Should().BeTrue();
    }

    [Fact]
    public async Task It_reads_a_declared_switch_channel_member_as_a_boolean()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId,
            new CanonicalContracts.SwitchDevice(deviceId, "ext-switch", "Switch", Online: true, LastUpdateUtc: Now,
                Channels: [new CanonicalContracts.SwitchChannel(1, IsOn: false), new CanonicalContracts.SwitchChannel(2, IsOn: true)]),
            Described(DeviceType.Switch, Channels("switch.channels", 1, 2)));

        (await Run(db, "switch.channels[2].isOn"))["Value"].Should().Be(true);
        (await Run(db, "switch.channels[1].isOn"))["Value"].Should().Be(false);
    }

    [Fact]
    public async Task A_key_no_source_declares_fails_with_the_capability_missing_code_though_the_state_holds_it()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: true), Described(DeviceType.Light, Present("light.brightness", CapabilityKind.Number)));

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be("device.capability.missing");
    }

    [Fact]
    public async Task A_channel_no_source_declares_fails_with_the_channel_missing_code()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId,
            new CanonicalContracts.SwitchDevice(deviceId, "ext-switch", "Switch", Online: true, LastUpdateUtc: Now,
                Channels: [new CanonicalContracts.SwitchChannel(1, IsOn: true), new CanonicalContracts.SwitchChannel(2, IsOn: true)]),
            Described(DeviceType.Switch, Channels("switch.channels", 1)));

        var act = () => Run(db, "switch.channels[2].isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public async Task A_declared_key_the_state_holds_no_value_for_fails_the_node_naming_the_key()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(brightness: null),
            Described(DeviceType.Light, Present("light.isOn", CapabilityKind.Toggle), Present("light.brightness", CapabilityKind.Number)));

        var act = () => Run(db, "light.brightness");

        var failure = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Should().NotBeOfType<DeviceTargetException>();
        failure.Message.Should().Contain("light.brightness");
    }

    [Fact]
    public async Task A_device_with_no_online_source_fails_as_offline_though_it_holds_a_state()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());
        var device = db.LogicalDevices.Include(d => d.Sources).Single(d => d.Id == deviceId);
        device.RecordSourceHealth(device.Sources.Single().Id, Reeve.Domain.Entities.SourceHealth.Offline, Now);
        db.SaveChanges();

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceOffline);
    }

    [Fact]
    public async Task A_device_left_with_no_source_fails_as_not_found_rather_than_offline()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());
        db.DeviceSources.RemoveRange(db.DeviceSources.ToList());
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Fact]
    public async Task An_id_naming_no_device_fails_as_not_found()
    {
        using var db = CreateDb();

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Theory]
    [InlineData("light.color")]
    [InlineData("scenecontroller.channels[1].isOn")]
    [InlineData("light.nonexistent")]
    public async Task A_key_the_catalogue_gives_no_term_fails_with_its_code(string key)
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());

        var act = () => Run(db, key);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue);
    }

    [Fact]
    public async Task A_target_that_is_not_a_property_ref_is_refused_naming_the_port()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());

        var act = () => new GetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Target"] = $"{deviceId:D}:light.isOn" }, Context(db), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'Target'*");
    }

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Number")]
    [InlineData("String")]
    [InlineData("Collection<String>")]
    public void A_node_with_a_literal_target_compiles_for_every_argument(string typeArgument)
    {
        var result = Compile(new GetPropertyBlockFactory(), typeArgument, deviceId, "light.isOn");

        result.Diagnostics.Should().BeEmpty();
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_node_bound_to_an_argument_the_constructor_does_not_admit_does_not_compile()
    {
        Compile(new GetPropertyBlockFactory(), "Int", deviceId, "light.isOn").Succeeded.Should().BeFalse();
    }
}
